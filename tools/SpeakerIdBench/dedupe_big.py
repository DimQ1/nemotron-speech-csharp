"""Voice-library thresholds that do not depend on the library size (section 12.x), measured on the people of the large-library
study (embed_big.py output, DEV / TEST split of large_library_core).

  duplicate voice : the same person enrolled twice from DISJOINT speech. A = enrolment vector (en: the first clip, one vector of
      about 3 to 5 s; ru: the centroid of clips 1 to 3, about 12 to 15 s), B = the mean of the person's 5 s probe windows (clips after
      the enrolment, 1 to 2 windows, 5 to 10 s). 'caught' = cosine(A, B) >= T_dup for the same person, 'flagged' = the same for two
      DIFFERENT people (all pairs A_i, B_j, i != j on one side).
      T_dup is picked on DEV: the smallest 0.01-step threshold that flags at most 0.1 % of different-person pairs.
  same name, different voice : a 3 s probe that the user assigns to an existing person. 'question' when cosine(enrolment, probe) < T_q.
      T_q is picked on DEV as the 1st percentile of the same-person scores (1 % of correct assignments raise a needless question);
      TEST gives the share of same-person probes that raise it and the share of different-person probes (a wrong assignment) that do.
Every number is printed for DEV (where the pick was made) and TEST (the honest number).
  python dedupe_big.py --emb-dir F:/.../titanet/emb/titanet_large [--emb-dir2 ...]  --label titanet_large
"""
import argparse, json, sys
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))
import large_library_core as C
import spkid_common as S


def side_arrays(pl, lang):
    A = pl.E1 if lang == "en" else S.l2n(pl.E3.mean(1))
    P, own, _ = pl.probes[(5, "clean")]
    ne = len(pl.elig)
    B = np.zeros((ne, A.shape[1]), np.float32); have = np.zeros(ne, bool)
    for e in range(ne):
        m = own == e
        if m.any(): B[e] = P[m].mean(0); have[e] = True
    B = S.l2n(B)
    P3, own3, _ = pl.probes[(3, "clean")]
    k = own3 >= 0
    return A, B, have, P3[k], own3[k]


def stats(A, B, have):
    idx = np.nonzero(have)[0]
    M = A[idx] @ B[idx].T
    same = np.diag(M); diff = M[~np.eye(len(idx), dtype=bool)]
    return same, diff


def main():
    ap = argparse.ArgumentParser(); ap.add_argument("--emb-dir", required=True); ap.add_argument("--label", required=True)
    ap.add_argument("--out", default=None); a = ap.parse_args()
    big = S.ROOT / "big"
    res = {}
    for lang in ("ru", "en"):
        pools = C.load(lang, big, a.emb_dir)
        arr = {s: side_arrays(pools[s], lang) for s in ("dev", "test")}
        sd, dd = stats(*arr["dev"][:3]); st, dt = stats(*arr["test"][:3])
        grid = np.arange(0.30, 0.95, 0.01)
        t_dup = next((float(t) for t in grid if np.mean(dd >= t) <= 0.001), 0.95)
        # question threshold: 1st percentile of DEV same-person 3 s probe scores against the enrolment vector
        def q_scores(side):
            A, B, have, P3, own3 = arr[side]
            s_all = P3 @ A.T
            same = s_all[np.arange(len(P3)), own3]
            m = s_all.copy(); m[np.arange(len(P3)), own3] = -9; diff = m.max(1)  # best other person (worst case for a wrong assignment)
            rnd = np.take_along_axis(m, np.random.default_rng(0).integers(0, A.shape[0] - 1, (len(P3), 1)), 1)[:, 0]
            return same, diff, rnd
        sq_d, dq_d, rq_d = q_scores("dev"); sq_t, dq_t, rq_t = q_scores("test")
        t_q = float(np.percentile(sq_d, 1))
        res[lang] = dict(
            people=dict(dev=int(len(sd)), test=int(len(st))),
            same_pct={s: [round(float(v), 3) for v in np.percentile(x, [1, 5, 50])] for s, x in (("dev", sd), ("test", st))},
            diff_pct={s: [round(float(v), 3) for v in np.percentile(x, [50, 99, 99.9, 100])] for s, x in (("dev", dd), ("test", dt))},
            T_dup=round(t_dup, 2),
            dup={s: dict(caught=round(100 * float(np.mean(same >= t_dup)), 1), flagged=round(100 * float(np.mean(diff >= t_dup)), 3))
                 for s, same, diff in (("dev", sd, dd), ("test", st, dt))},
            T_q=round(t_q, 3),
            question={s: dict(same_question=round(100 * float(np.mean(sq < t_q)), 1), other_best_question=round(100 * float(np.mean(dq < t_q)), 1),
                              other_random_question=round(100 * float(np.mean(rq < t_q)), 1))
                      for s, sq, dq, rq in (("dev", sq_d, dq_d, rq_d), ("test", sq_t, dq_t, rq_t))},
            question_margin=dict(T=round(t_q - 0.10, 3), same_question=round(100 * float(np.mean(sq_t < t_q - 0.10)), 1), other_random_question=round(100 * float(np.mean(rq_t < t_q - 0.10)), 1),
                                 other_best_question=round(100 * float(np.mean(dq_t < t_q - 0.10)), 1)))
        print(a.label, lang, json.dumps(res[lang]), flush=True)
    if a.out: json.dump(res, open(a.out, "w"), indent=1)


if __name__ == "__main__":
    main()
