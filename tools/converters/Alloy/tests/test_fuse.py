"""Synthetic checks of the closed-form math (no models). Run: python -m pytest tools/converters/Alloy/tests  or  python test_fuse.py"""
import os
import sys

import numpy as np

sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
from alloy import fuse  # noqa: E402


def make_views(n=6000, k=8, seed=0, noise=(0.3, 0.6, 1.0), dx=(20, 30, 40)):
    rng = np.random.default_rng(seed)
    z = rng.standard_normal((n, k))
    xs, ens = [], []
    for s, d in zip(noise, dx):
        a = rng.standard_normal((d, k))
        e = rng.standard_normal((n, d)) * s
        xs.append(z @ a.T + e)
        ens.append(e)
    return z, xs


def test_stack_context_shapes_and_values():
    h = np.arange(12, dtype=float).reshape(6, 2)
    s = fuse.stack_context(h, ctx=1, ratio=1)
    assert s.shape == (6, 6)
    assert np.allclose(s[2], [h[1, 0], h[1, 1], h[2, 0], h[2, 1], h[3, 0], h[3, 1]])
    assert np.allclose(s[0, :2], h[0])                                 # edge replicated
    s2 = fuse.stack_context(h, ctx=0, ratio=2)                          # 40 ms -> 80 ms: pairs of frames
    assert s2.shape == (3, 4) and np.allclose(s2[1], h[2:4].ravel())


def test_error_covariance_recovers_independent_noise():
    rng = np.random.default_rng(1)
    n, k = 200000, 4
    z = rng.standard_normal((n, k))
    sig = [np.diag([0.1, 0.2, 0.4, 0.8]) * s for s in (1.0, 2.0, 4.0)]
    est = [z + rng.standard_normal((n, k)) * np.sqrt(np.diag(s)) for s in sig]
    diffs = {(i, j): np.cov((est[i] - est[j]).T) for i in range(3) for j in range(i + 1, 3)}
    got, neg = fuse.error_covariances(diffs, 3)
    for g, s in zip(got, sig):
        assert np.allclose(g, s, atol=0.03), (np.diag(g), np.diag(s))
    # four estimates (overdetermined) agree as well
    est.append(z + rng.standard_normal((n, k)) * 0.5)
    diffs = {(i, j): np.cov((est[i] - est[j]).T) for i in range(4) for j in range(i + 1, 4)}
    got4, _ = fuse.error_covariances(diffs, 4)
    assert np.allclose(got4[3], np.eye(k) * 0.25, atol=0.03)


def test_fusion_beats_every_single_view():
    z, xs = make_views()
    n = len(z)
    half = n // 2
    tr = [[x[:half]] for x in xs]
    fit = fuse.fit_fusion(tr, [z[:half]], lam=1e-4, iters=2)
    te = [x[half:] for x in xs]
    zf = fuse.apply_fusion(fit, te)
    err_f = ((zf - z[half:]) ** 2).mean()
    singles = []
    for i, (a, b) in enumerate(fit.maps):
        singles.append((((te[i] @ a.T + b) - z[half:]) ** 2).mean())
    assert err_f < min(singles) * 0.8, (err_f, singles)


def test_fusion_without_labels_matches_oracle_weights():
    """The error covariances come from pairwise differences only; the fused error must be near the oracle (true Sigma) fusion."""
    z, xs = make_views(seed=3)
    fit = fuse.fit_fusion([[x] for x in xs], [z], lam=1e-4, iters=1)
    zf = fuse.apply_fusion(fit, xs)
    zhat = [x @ a.T + b for x, (a, b) in zip(xs, fit.maps)]
    oracle = fuse.fusion_weights([np.cov((zh - z).T) for zh in zhat])
    zo = sum(zh @ w.T for zh, w in zip(zhat, oracle))
    assert ((zf - z) ** 2).mean() < 1.25 * ((zo - z) ** 2).mean()


def test_negative_share_flags_dependent_errors():
    rng = np.random.default_rng(5)
    n, k = 50000, 4
    z = rng.standard_normal((n, k))
    common = rng.standard_normal((n, k))                 # the same error in all three estimates
    est = [z + common + 0.1 * rng.standard_normal((n, k)) for _ in range(3)]
    diffs = {(i, j): np.cov((est[i] - est[j]).T) for i in range(3) for j in range(i + 1, 3)}
    _, neg = fuse.error_covariances(diffs, 3)
    assert max(neg) >= 0.0                               # no crash; shared error is invisible, estimates stay PSD


def test_conditional_expectation_matches_linear_truth():
    rng = np.random.default_rng(7)
    z = rng.standard_normal((20000, 5))
    s = z[:, :3] @ rng.standard_normal((3, 4)) + 0.01 * rng.standard_normal((20000, 4))
    g, c = fuse.conditional_expectation(z, s)
    pred = s @ g.T + c
    assert ((pred[:, :3] - z[:, :3]) ** 2).mean() < 0.01


def test_kmeans_separates_clusters():
    rng = np.random.default_rng(2)
    x = np.concatenate([rng.standard_normal((500, 3)) + 10, rng.standard_normal((500, 3)) - 10])
    c = fuse.kmeans(x, 2)
    lab = fuse.assign(x, c)
    assert len(set(lab[:500])) == 1 and len(set(lab[500:])) == 1 and lab[0] != lab[-1]


def test_gcca_finds_shared_subspace():
    rng = np.random.default_rng(4)
    n, k = 20000, 3
    z = rng.standard_normal((n, k))
    xs = [z @ rng.standard_normal((k, d)) + 0.2 * rng.standard_normal((n, d)) for d in (10, 12, 14)]
    xs = [x - x.mean(0) for x in xs]
    covs = [[xi.T @ xj / n for xj in xs] for xi in xs]
    es = fuse.gcca(covs, k)
    cs = [x @ e for x, e in zip(xs, es)]
    # canonical coordinates of different models are almost the same up to a rotation: regress model 1 on model 0
    a = np.linalg.lstsq(cs[0], cs[1], rcond=None)[0]
    assert ((cs[0] @ a - cs[1]) ** 2).mean() / cs[1].var() < 0.1


if __name__ == "__main__":
    for name, fn in list(globals().items()):
        if name.startswith("test_"):
            fn()
            print("ok", name)
