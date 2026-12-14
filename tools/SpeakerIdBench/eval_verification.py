"""Speaker verification EER / minDCF on the downloaded CV17 subset, per model.

Trials are made of DIFFERENT clips only. Client ids are split deterministically into DEV (30 %) and TEST (70 %);
the score offset (mean embedding for centring) is estimated on DEV only, every reported number is on TEST clients.

Sets:  ru   same-language Russian        (100 clients x 8 clips)
       en   same-language English        (<= 3 clips per client: that is all CV has)
       cross  en clip vs ru clip of the SAME client (24 clients present in both languages) vs en/ru clips of
              different clients
Scoring: cosine on raw embeddings ("raw") and cosine after subtracting the DEV mean embedding ("centred").
  python eval_verification.py [--models a,b] [--out result.json]
"""
import argparse, collections, itertools, json, sys
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))
import spkid_common as S


def split_of(client: str) -> str:
    return "dev" if int(client[:4], 16) % 10 < 3 else "test"


def load_clips():
    sel = json.load(open(S.ROOT / "cv" / "selected.json"))
    cross = set(sel["cross"])
    clips = []  # (key, lang, client)
    for lang in ("ru", "en"):
        for f in sorted((S.ROOT / "cv" / lang).glob("*.wav")):
            clips.append((f"{lang}/{f.stem}", lang, f.stem.split("_")[0]))
    return clips, cross


def trials(idx_a, idx_b, client, same_set=True, max_nt=400_000, rng=None):
    """All target pairs and (a capped random sample of) non-target pairs between two index lists."""
    t, n = [], []
    if same_set:
        pairs = itertools.combinations(idx_a, 2)
    else:
        pairs = itertools.product(idx_a, idx_b)
    for i, j in pairs:
        (t if client[i] == client[j] else n).append((i, j))
    if len(n) > max_nt:
        n = [n[k] for k in rng.choice(len(n), max_nt, replace=False)]
    return t, n


def evaluate(E, pairs_t, pairs_n):
    if not pairs_t:
        return None
    a = np.array(pairs_t + pairs_n)
    sc = np.einsum("ij,ij->i", E[a[:, 0]], E[a[:, 1]])
    lab = np.array([1] * len(pairs_t) + [0] * len(pairs_n))
    eer, dcf = S.eer_mindcf(sc, lab)
    return dict(eer=round(eer, 2), mindcf=round(float(dcf), 3), n_target=len(pairs_t), n_nontarget=len(pairs_n))


def main():
    ap = argparse.ArgumentParser(); ap.add_argument("--models", default=",".join(S.MODELS)); ap.add_argument("--out", default=str(S.ROOT / "verification.json"))
    a = ap.parse_args()
    clips, cross = load_clips()
    rng = np.random.default_rng(0)
    res = {}
    for name in a.models.split(","):
        z = np.load(S.ROOT / "emb" / f"{name}.npz")
        keep = [c for c in clips if c[0] in z.files]
        keys = [c[0] for c in keep]; lang = [c[1] for c in keep]; client = [c[2] for c in keep]
        X = np.stack([z[k] for k in keys])
        dev = [i for i, c in enumerate(client) if split_of(c) == "dev" and c not in cross]
        mu = S.l2n(X[dev]).mean(0)
        res[name] = {}
        for variant in ("raw", "centred"):
            E = S.l2n(X - mu) if variant == "centred" else S.l2n(X)
            r = {}
            for lg in ("ru", "en"):
                for sp in ("dev", "test"):
                    idx = [i for i, c in enumerate(client) if lang[i] == lg and c not in cross and split_of(c) == sp]
                    t, n = trials(idx, None, client, True, rng=rng)
                    r[f"{lg}_{sp}"] = evaluate(E, t, n)
            # cross-language: en x ru, targets only for the cross clients; the non-targets use the same two pools
            en_idx = [i for i, c in enumerate(client) if lang[i] == "en" and (client[i] in cross or split_of(client[i]) == "test")]
            ru_idx = [i for i, c in enumerate(client) if lang[i] == "ru" and (client[i] in cross or split_of(client[i]) == "test")]
            t, n = trials(en_idx, ru_idx, client, False, rng=rng)
            r["cross_en_ru"] = evaluate(E, t, n)
            res[name][variant] = r
        print(name, {v: {k: (x["eer"], x["mindcf"]) for k, x in res[name][v].items() if x} for v in res[name]}, flush=True)
    json.dump(res, open(a.out, "w"), indent=1)


if __name__ == "__main__":
    main()
