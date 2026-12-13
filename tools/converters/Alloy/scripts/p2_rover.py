"""ROVER control (plan step 3b): word-level voting over the hypotheses of several systems (WerEval --hyp-out files), no confidences (ties go to the first system listed).
usage: p2_rover.py <hyp dir> <label1> <label2> <label3> [...]   -> per language WER of every system and of the ROVER output, TEST references from Test-Audio/cv17 / phase2/test
Alignment: progressive, the first system is the backbone, every next system is aligned (edit distance) to the current confusion network; a slot's winner is the most frequent word
(a 'null' slot wins when more than half of the systems have no word there)."""
import os, sys
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
from alloy.common import tokenize, wer, per_file_errors, sign_test, clip_names, load_clip

NULL = ""


def align(net, hyp):
    """net: list of slots (list of words incl. NULL); hyp: list of words. Returns the new net with hyp added (edit distance with slot-majority cost)."""
    n, m = len(net), len(hyp)
    def sc(i, j):
        slot = net[i]
        return 0 if hyp[j] in slot else 1
    D = [[0] * (m + 1) for _ in range(n + 1)]
    for i in range(1, n + 1):
        D[i][0] = i
    for j in range(1, m + 1):
        D[0][j] = j
    for i in range(1, n + 1):
        for j in range(1, m + 1):
            D[i][j] = min(D[i - 1][j] + 1, D[i][j - 1] + 1, D[i - 1][j - 1] + sc(i - 1, j - 1))
    i, j, out = n, m, []
    k = len(net[0]) if net else 0
    while i > 0 or j > 0:
        if i > 0 and j > 0 and D[i][j] == D[i - 1][j - 1] + sc(i - 1, j - 1):
            out.append(net[i - 1] + [hyp[j - 1]]); i -= 1; j -= 1
        elif i > 0 and D[i][j] == D[i - 1][j] + 1:
            out.append(net[i - 1] + [NULL]); i -= 1
        else:
            out.append([NULL] * k + [hyp[j - 1]]); j -= 1
    return out[::-1]


def rover(hyps: list[list[str]]) -> list[str]:
    net = [[w] for w in hyps[0]]
    for h in hyps[1:]:
        net = align(net, h)
    out = []
    for slot in net:
        cnt = {}
        for w in slot:
            cnt[w] = cnt.get(w, 0) + 1
        best = max(cnt.items(), key=lambda kv: (kv[1], -slot.index(kv[0])))[0]
        if best != NULL:
            out.append(best)
    return out


if __name__ == "__main__":
    d, labels = sys.argv[1], sys.argv[2:]
    H = {}
    for lb in labels:
        H[lb] = {}
        for line in open(os.path.join(d, lb + ".tsv"), encoding="utf-8"):
            f, _, h = line.rstrip("\n").partition("\t")
            H[lb][f.replace("\\", "/")] = h
    files = sorted(set.intersection(*[set(h) for h in H.values()]))
    for lang in sorted({f.split("/")[0] for f in files}):
        fs = [f for f in files if f.startswith(lang + "/")]
        refs = [load_clip("test", lang, f.split("/")[1][:-4]).ref for f in fs]
        rv = [" ".join(rover([tokenize(H[lb][f]) for lb in labels])) for f in fs]
        errs = {lb: per_file_errors(refs, [H[lb][f] for f in fs]) for lb in labels}
        er = per_file_errors(refs, rv)
        n = sum(len(tokenize(r)) for r in refs)
        row = " ".join(f"{lb}={100 * errs[lb].sum() / n:.2f}%" for lb in labels)
        best = min(labels, key=lambda lb: errs[lb].sum())
        wa, wb, p = sign_test(er, errs[best])
        print(f"{lang}: {row} | ROVER={100 * er.sum() / n:.2f}% ({er.sum()}/{n}) vs best single {best}: better {wa} / worse {wb} p={p:.3f}")
