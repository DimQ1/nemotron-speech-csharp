"""Commit rules for an AED in buffered windows, evaluated on cached window decodes (p2_cohere_stream.py --dump).
usage: python -I p2_cohere_commit.py <dump.jsonl> <set> [--rule time|anchor|agree|both|offline] [--slack S] [--k N] [--out tsv]
Rules (all start from the same window transcripts, windows start at frame-aligned safe_end - left):
  time    words whose start is after the last committed word end and whose end <= safe_end (CTC/boundary-head times)
  anchor  like time, but the already committed words are found by TEXT (edit distance of the committed tail against the window prefix) instead of by time
  agree   anchored; commit the longest common prefix of the leftover hypothesis of the previous step and this step (LocalAgreement-2), no time rule
  both    agree AND the word starts before safe_end + slack
  lag     anchored; commit all candidates except the last int(slack) words of the hypothesis
  last    anchored; commit what ends <= safe_end only if it agrees with the previous step's hypothesis at the same index
Final step (flush) commits everything left."""
import os, sys, json, argparse
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
from alloy.common import load_clip, wer, tokenize

SR = 16000


def norm(w: str) -> str:
    return "".join(tokenize(w))


def edit(a, b):
    prev = list(range(len(b) + 1))
    for i in range(1, len(a) + 1):
        cur = [i] + [0] * len(b)
        for j in range(1, len(b) + 1):
            cur[j] = min(prev[j] + 1, cur[j - 1] + 1, prev[j - 1] + (a[i - 1] != b[j - 1]))
        prev = cur
    return prev


def anchor_index(tail: list[str], H: list[str]) -> int:
    """number of leading words of H that correspond to the committed tail (min edit distance of tail vs H[:m], ties -> smaller |m - len(tail)|)"""
    if not tail:
        return 0
    # distance of tail to each prefix H[:m] = last row of the DP over (tail x H)
    row = edit(tail, H)
    best, bm = 1e9, 0
    for m, d in enumerate(row):
        cost = d + 0.001 * abs(m - len(tail))
        if cost < best:
            best, bm = cost, m
    return bm


def run_clip(rec, rule: str, slack: float, kmax: int):
    plan, wl = rec["plan"], rec["words"]
    C: list[tuple[str, float, float]] = []
    boundary = 0.0
    prev_rest: list[str] = []
    first = None
    for (ws, t, safe, flush), words in zip(plan, wl):
        off = ws / SR
        H = [(w, s + off, e + off) for w, s, e in words]
        hn = [norm(w) for w, _, _ in H]
        if rule == "offline":
            if flush:
                return " ".join(w for w, _, _ in H), t / SR
            continue
        if rule == "time":
            cands = [x for x in H if x[1] >= boundary - 0.05]
            m0 = len(H) - len(cands)
        else:
            k = 0
            tailw = [c for c in C if c[2] >= off + 0.1][-kmax:]
            tail = [norm(c[0]) for c in tailw]
            m0 = min(len(C), len(H)) if ws == 0 else anchor_index(tail, hn)     # a window from the clip start: the committed words are its prefix
            cands = H[m0:]
        cn = [hn[m0 + i] for i in range(len(cands))]
        n_commit = 0
        if rule in ("time", "anchor"):
            for w, s, e in cands:
                if not flush and e > safe / SR:
                    break
                n_commit += 1
        elif rule == "lag":
            n_commit = len(cands) if flush else max(0, len(cands) - int(slack))
        elif rule in ("agree", "both", "last"):
            agree = 0
            while agree < len(cn) and agree < len(prev_rest) and cn[agree] == prev_rest[agree]:
                agree += 1
            if flush:
                n_commit = len(cands)
            elif rule == "agree":
                n_commit = agree
            elif rule == "both":
                n_commit = 0
                while n_commit < agree and cands[n_commit][1] <= safe / SR + slack:
                    n_commit += 1
            else:
                n_commit = 0
                while n_commit < agree and cands[n_commit][2] <= safe / SR:
                    n_commit += 1
        if n_commit:
            if first is None:
                first = t / SR
            C += cands[:n_commit]
            boundary = cands[n_commit - 1][2]
        prev_rest = cn[n_commit:]
        if flush:
            break
    return " ".join(w for w, _, _ in C), first


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("dump"); ap.add_argument("set")
    ap.add_argument("--rule", default="anchor"); ap.add_argument("--slack", type=float, default=0.0)
    ap.add_argument("--k", type=int, default=8); ap.add_argument("--out", default=None)
    a = ap.parse_args()
    recs = [json.loads(l) for l in open(a.dump, encoding="utf-8")]
    by = {}
    for r in recs:
        by.setdefault(r["lang"], []).append(r)
    outf = open(a.out, "w", encoding="utf-8") if a.out else None
    for lang, rs in by.items():
        refs, hyps, lat = [], [], []
        for r in rs:
            h, first = run_clip(r, a.rule, a.slack, a.k)
            hyps.append(h); refs.append(load_clip(a.set, lang, r["clip"]).ref)
            if first is not None:
                lat.append(first)
            if outf:
                outf.write(f"{lang}/{r['clip']}.wav\t{h}\n")
        w, e, n = wer(refs, hyps)
        print(f"{lang} rule={a.rule} slack={a.slack}: WER {w:.2f}% ({e}/{n}) clips {len(rs)} first-commit mean {sum(lat)/max(len(lat),1):.2f}s")
