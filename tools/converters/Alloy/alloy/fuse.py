"""Closed-form math of the alloy (plan sections 3.1, 3.2, 3.5). Pure numpy; no models, no training.

  * context stacking and canonical time grid (T_M, delta_M)
  * streaming second-moment accumulation (CovAccumulator) and ridge regression from covariances: A = C_zx (C_xx + lam I)^-1
  * error covariances of k >= 3 estimates of one quantity from pairwise differences, PSD projection
  * inverse-covariance fusion z* = (sum S_M^-1)^-1 sum S_M^-1 zhat_M, iterated against the bias to the anchor
  * k-means clusters (conditions) and the Gaussian conditional expectation for missing branches (streaming drafts)
  * MAX-VAR GCCA canonical space for any set of models
"""
from __future__ import annotations

from dataclasses import dataclass, field

import numpy as np


# ----------------------------------------------------------------------------------------------------------- time grid

def stack_context(h: np.ndarray, ctx: int, step: int = 1, ratio: int = 1) -> np.ndarray:
    """Features of one model on the canonical grid.

    h: [T, D] frames of the model (frame step r_M). ratio = frames of this model per canonical frame (2 for a 40 ms model on an
    80 ms grid). The canonical frame t sees model frames ratio*t - ctx*step ... ratio*t + ratio - 1 + ctx*step (edge-replicated),
    concatenated. Output [ceil(T/ratio), D * (ratio + 2*ctx)].
    """
    T = h.shape[0]
    Tc = -(-T // ratio)
    pad = ctx * step
    hp = np.concatenate([np.repeat(h[:1], pad, 0), h, np.repeat(h[-1:], pad + ratio, 0)], 0) if pad or ratio > 1 else h
    parts = []
    width = ratio + 2 * ctx if step == 1 else None
    offs = list(range(-ctx * step, 0, step)) + list(range(ratio)) + list(range(ratio, ratio + ctx * step, step))
    base = np.arange(Tc) * ratio + pad
    for o in offs:
        parts.append(hp[base + o])
    return np.concatenate(parts, 1)


def shift_frames(x: np.ndarray, delta: int) -> np.ndarray:
    """x'[t] = x[t + delta] with edge replication (delta_M of the passport)."""
    if delta == 0:
        return x
    T = x.shape[0]
    idx = np.clip(np.arange(T) + delta, 0, T - 1)
    return x[idx]


# ---------------------------------------------------------------------------------------------------- moments / ridge

class CovAccumulator:
    """Streaming first and second moments of pairs (x, z); activations never need to be stored."""

    def __init__(self, dx: int, dz: int):
        self.n = 0
        self.sx = np.zeros(dx)
        self.sz = np.zeros(dz)
        self.sxx = np.zeros((dx, dx))
        self.szx = np.zeros((dz, dx))
        self.szz = np.zeros((dz, dz))

    def update(self, x: np.ndarray, z: np.ndarray):
        x = x.astype(np.float64)
        z = z.astype(np.float64)
        self.n += x.shape[0]
        self.sx += x.sum(0)
        self.sz += z.sum(0)
        self.sxx += x.T @ x
        self.szx += z.T @ x
        self.szz += z.T @ z

    def centered(self):
        mx, mz = self.sx / self.n, self.sz / self.n
        cxx = self.sxx / self.n - np.outer(mx, mx)
        czx = self.szx / self.n - np.outer(mz, mx)
        czz = self.szz / self.n - np.outer(mz, mz)
        return mx, mz, cxx, czx, czz


def ridge(acc: CovAccumulator, lam: float) -> tuple[np.ndarray, np.ndarray, float]:
    """A, b minimizing ||z - (A x + b)||^2 + lam*tr-scaled ||A||^2; returns also the explained variance fraction.

    lam is relative: lam * mean(diag(C_xx)) is added to the diagonal, so it does not depend on the feature scale."""
    mx, mz, cxx, czx, czz = acc.centered()
    reg = lam * np.trace(cxx) / cxx.shape[0]
    a = np.linalg.solve(cxx + reg * np.eye(cxx.shape[0]), czx.T).T       # [dz, dx]
    b = mz - a @ mx
    resid = np.trace(czz) - 2 * np.trace(a @ czx.T) + np.trace(a @ cxx @ a.T)
    return a, b, float(1 - resid / np.trace(czz))


# ---------------------------------------------------------------------------------------------- error covariance (k >= 3)

def psd_project(s: np.ndarray, floor: float = 1e-9) -> tuple[np.ndarray, float]:
    """Nearest PSD matrix by eigenvalue clipping; returns it and the share of negative eigenvalue mass (dependence indicator)."""
    s = (s + s.T) / 2
    w, v = np.linalg.eigh(s)
    neg = float(-w[w < 0].sum() / max(np.abs(w).sum(), 1e-30))
    w = np.maximum(w, floor * max(w.max(), 1e-30))
    return (v * w) @ v.T, neg


def error_covariances(diffs: dict[tuple[int, int], np.ndarray], m: int) -> tuple[list[np.ndarray], list[float]]:
    """Sigma_i from D_ij = Cov(zhat_i - zhat_j) = Sigma_i + Sigma_j (independent errors), least squares over all pairs.

    (m-2) Sigma_i + S = R_i with S = sum_{i<j} D_ij / (m-1), R_i = sum_{j != i} D_ij. For m = 3 this is (D_ij + D_ik - D_jk) / 2."""
    if m < 3:
        raise ValueError("error covariances are identifiable only for k >= 3 estimates")

    def d(i, j):
        return diffs[(i, j)] if (i, j) in diffs else diffs[(j, i)]

    s_tot = sum(d(i, j) for i in range(m) for j in range(i + 1, m)) / (m - 1)
    sig, neg = [], []
    for i in range(m):
        r = sum(d(i, j) for j in range(m) if j != i)
        p, n = psd_project((r - s_tot) / (m - 2))
        sig.append(p)
        neg.append(n)
    return sig, neg


def fusion_weights(sigmas: list[np.ndarray], ridge_rel: float = 1e-3) -> list[np.ndarray]:
    """Matrices M_i (k x k) with z* = sum_i M_i zhat_i, M_i = (sum_j S_j^-1)^-1 S_i^-1."""
    inv = []
    for s in sigmas:
        s = s + ridge_rel * np.trace(s) / s.shape[0] * np.eye(s.shape[0])
        inv.append(np.linalg.inv(s))
    tot = np.linalg.inv(sum(inv))
    return [tot @ p for p in inv]


@dataclass
class FusionFit:
    maps: list[tuple[np.ndarray, np.ndarray]]       # (A_M, b_M) per model: zhat_M = A_M x_M + b_M
    weights: list[np.ndarray]                       # M_i
    sigmas: list[np.ndarray]
    neg_share: list[float]
    explained: list[float] = field(default_factory=list)


def fit_fusion(xs: list[list[np.ndarray]], z_anchor: list[np.ndarray], anchor_index: int = 0, lam: float = 1e-2,
               iters: int = 3, ridge_rel: float = 1e-3) -> FusionFit:
    """xs[m][clip] = features of model m on the canonical grid; z_anchor[clip] = the anchor decoder input z_P.

    Iteration 0 regresses every model on the anchor z. Iteration k >= 1 regresses on the previous fused z* instead (removes the bias
    to the anchor's own errors). Error covariances are measured from pairwise differences of the estimates (labels are not used)."""
    m = len(xs)
    target = [z.astype(np.float64) for z in z_anchor]
    fit = None
    for it in range(iters):
        maps, expl = [], []
        for i in range(m):
            acc = CovAccumulator(xs[i][0].shape[1], target[0].shape[1])
            for x, z in zip(xs[i], target):
                acc.update(x, z)
            a, b, ev = ridge(acc, lam)
            maps.append((a, b))
            expl.append(ev)
        zhat = [[x @ a.T + b for x in xs[i]] for i, (a, b) in enumerate(maps)]
        diffs = {}
        for i in range(m):
            for j in range(i + 1, m):
                d = np.concatenate([zi - zj for zi, zj in zip(zhat[i], zhat[j])], 0)
                d = d - d.mean(0)
                diffs[(i, j)] = d.T @ d / d.shape[0]
        sig, neg = error_covariances(diffs, m)
        w = fusion_weights(sig, ridge_rel)
        fit = FusionFit(maps, w, sig, neg, expl)
        target = [sum(w[i] @ zhat[i][c].T for i in range(m)).T for c in range(len(target))]
    return fit


def apply_fusion(fit: FusionFit, xs: list[np.ndarray]) -> np.ndarray:
    return sum((x @ a.T + b) @ w.T for (a, b), w, x in zip(fit.maps, fit.weights, xs))


# ---------------------------------------------------------------------------------------------------- conditions (K-means)

def kmeans(x: np.ndarray, k: int, iters: int = 25, seed: int = 0) -> np.ndarray:
    rng = np.random.default_rng(seed)
    c = x[rng.choice(len(x), k, replace=False)].astype(np.float64)
    for _ in range(iters):
        d = ((x[:, None, :] - c[None]) ** 2).sum(-1) if len(x) * k * x.shape[1] < 5e8 else _chunked_dist(x, c)
        lab = d.argmin(1)
        for j in range(k):
            sel = x[lab == j]
            if len(sel):
                c[j] = sel.mean(0)
    return c


def _chunked_dist(x, c, chunk=20000):
    out = np.empty((len(x), len(c)))
    c2 = (c ** 2).sum(1)
    for s in range(0, len(x), chunk):
        xs = x[s:s + chunk]
        out[s:s + chunk] = (xs ** 2).sum(1)[:, None] - 2 * xs @ c.T + c2[None]
    return out


def assign(x: np.ndarray, centers: np.ndarray) -> np.ndarray:
    return _chunked_dist(x.astype(np.float64), centers).argmin(1)


# -------------------------------------------------------------------------------------- conditional expectation (drafts)

def conditional_expectation(z: np.ndarray, zhat_s: np.ndarray, reg: float = 1e-3):
    """Gaussian E[z | zhat_S] = mu + C_{z,S} C_{S,S}^-1 (zhat_S - mu_S): returns (G, c) with z ~ G zhat_S + c."""
    mu_z, mu_s = z.mean(0), zhat_s.mean(0)
    zc, sc = z - mu_z, zhat_s - mu_s
    css = sc.T @ sc / len(sc)
    czs = zc.T @ sc / len(sc)
    g = czs @ np.linalg.inv(css + reg * np.trace(css) / css.shape[0] * np.eye(css.shape[0]))
    return g, mu_z - g @ mu_s


# ------------------------------------------------------------------------------------------------------------------ GCCA

def gcca(covs: list[list[np.ndarray]], k: int, lam: float = 1e-2) -> list[np.ndarray]:
    """MAX-VAR GCCA from covariance blocks covs[i][j] = Cov(x_i, x_j) (centered). Returns per model the matrix E_i [D_i, k] with
    canonical coordinates c = sum_i x_i E_i / m (each model's own estimate is x_i E_i), unit-variance orthogonal directions."""
    m = len(covs)
    inv_sqrt = []
    for i in range(m):
        c = covs[i][i] + lam * np.trace(covs[i][i]) / covs[i][i].shape[0] * np.eye(covs[i][i].shape[0])
        w, v = np.linalg.eigh(c)
        inv_sqrt.append((v / np.sqrt(np.maximum(w, 1e-12))) @ v.T)
    blocks = [[inv_sqrt[i] @ covs[i][j] @ inv_sqrt[j] for j in range(m)] for i in range(m)]
    big = np.block(blocks)
    w, v = np.linalg.eigh((big + big.T) / 2)
    idx = np.argsort(w)[::-1][:k]
    v = v[:, idx]
    sizes = np.cumsum([0] + [c[0].shape[1] if False else covs[i][i].shape[0] for i, c in enumerate(covs)])
    out = []
    for i in range(m):
        out.append(inv_sqrt[i] @ v[sizes[i]:sizes[i + 1]])
    return out
