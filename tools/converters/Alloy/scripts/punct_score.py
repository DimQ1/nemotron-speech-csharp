"""WER (WerEval normalisation) AND punctuation / capitalisation quality of `WerEval --hyp-out` files against Common Voice references (which carry punctuation).

usage: python -I punct_score.py <audio root holding <lang>/NNNN.txt> <lang> <hyp.tsv> [<hyp2.tsv> ...] [--fold-yo]
The TSV is `<lang>/NNNN.wav<TAB>raw hypothesis`; clips are matched by the path inside the TSV.

Columns:
  WER          WerEval's normaliser (lower case, tags and punctuation removed); --fold-yo also folds yo -> ye in reference and hypothesis
  start cap    share of non-empty hypotheses whose first letter is upper case (reference share in the first row)
  end mark     share of hypotheses ending in . ! ? (reference share in the first row)
  sent F1      F1 of the sentence mark (. ! ? or the ellipsis) after a word, over the words reference and hypothesis agree on
  comma F1     the same for commas
  case F1      F1 of "word starts with an upper-case letter" over the same words
"""
from __future__ import annotations

import difflib
import os
import re
import sys
import unicodedata

_TAG = re.compile(r"<[^>\s]+>")
SENT = set(".!?…")


def tokenize(text: str, fold_yo: bool = False) -> list[str]:
    t = _TAG.sub(" ", text.lower())
    if fold_yo:
        t = t.replace("ё", "е")
    out, cur = [], []
    for ch in t:
        if unicodedata.category(ch)[0] in ("L", "N"):
            cur.append(ch)
        elif cur:
            out.append("".join(cur)); cur = []
    if cur:
        out.append("".join(cur))
    return out


def levenshtein(a, b):
    prev = list(range(len(b) + 1))
    for i in range(1, len(a) + 1):
        cur = [i] + [0] * len(b)
        for j in range(1, len(b) + 1):
            cur[j] = min(prev[j] + 1, cur[j - 1] + 1, prev[j - 1] + (a[i - 1] != b[j - 1]))
        prev = cur
    return prev[len(b)]


def words(text: str, fold_yo: bool = False):
    """[(normalised token, starts upper, trailing class)]: one record per token; the trailing punctuation belongs to the last token of a chunk."""
    recs = []
    for chunk in _TAG.sub(" ", text).split():
        toks = tokenize(chunk, fold_yo)
        if not toks:
            continue
        letters = [c for c in chunk if unicodedata.category(c)[0] == "L"]
        up = bool(letters) and letters[0].isupper()
        # trailing punctuation = non-alphanumeric characters after the last letter/digit
        i = len(chunk)
        while i > 0 and unicodedata.category(chunk[i - 1])[0] not in ("L", "N"):
            i -= 1
        trail = chunk[i:]
        cls = "sent" if any(c in SENT for c in trail) else "comma" if "," in trail else "other" if trail else "none"
        for k, t in enumerate(toks):
            recs.append((t, up if k == 0 else False, cls if k == len(toks) - 1 else "none"))
    return recs


def first_letter_upper(text: str):
    for c in text:
        if unicodedata.category(c)[0] == "L":
            return c.isupper()
    return None


def ends_with_sentence_mark(text: str) -> bool:
    t = text.rstrip().rstrip("\"'»”)]")
    return bool(t) and t[-1] in SENT


class F1:
    def __init__(self):
        self.tp = self.fp = self.fn = 0

    def add(self, ref: bool, hyp: bool):
        self.tp += ref and hyp; self.fp += (not ref) and hyp; self.fn += ref and not hyp

    def value(self):
        p = self.tp / max(self.tp + self.fp, 1); r = self.tp / max(self.tp + self.fn, 1)
        return 100 * 2 * p * r / max(p + r, 1e-9)


def load_tsv(path):
    d = {}
    for line in open(path, encoding="utf-8"):
        line = line.rstrip("\n")
        if not line:
            continue
        k, _, v = line.partition("\t")
        d[k] = v
    return d


def score(root: str, lang: str, tsv: str, fold_yo: bool = False):
    hyp = load_tsv(tsv)
    keys = sorted(k for k in hyp if k.split("/")[0] == lang or "/" not in k)
    err = n = 0
    ne = 0
    cap = end = ref_cap = ref_end = 0
    sent, comma, case = F1(), F1(), F1()
    for k in keys:
        ref = open(os.path.join(root, lang, os.path.basename(k)[:-4] + ".txt"), encoding="utf-8").read().strip()
        h = hyp[k]
        rt, ht = tokenize(ref, fold_yo), tokenize(h, fold_yo)
        err += levenshtein(rt, ht); n += len(rt)
        if h.strip():
            ne += 1
            cap += bool(first_letter_upper(h)); end += ends_with_sentence_mark(h)
        ref_cap += bool(first_letter_upper(ref)); ref_end += ends_with_sentence_mark(ref)
        rw, hw = words(ref, fold_yo), words(h, fold_yo)
        sm = difflib.SequenceMatcher(a=[w[0] for w in rw], b=[w[0] for w in hw], autojunk=False)
        for a, b, size in sm.get_matching_blocks():
            for i in range(size):
                r, q = rw[a + i], hw[b + i]
                sent.add(r[2] == "sent", q[2] == "sent"); comma.add(r[2] == "comma", q[2] == "comma"); case.add(r[1], q[1])
    m = max(len(keys), 1)
    return dict(files=len(keys), words=n, errors=err, wer=100 * err / max(n, 1), start_cap=100 * cap / max(ne, 1), end_mark=100 * end / max(ne, 1),
                ref_start_cap=100 * ref_cap / m, ref_end_mark=100 * ref_end / m, sent_f1=sent.value(), comma_f1=comma.value(), case_f1=case.value())


def main(argv):
    fold = "--fold-yo" in argv
    argv = [a for a in argv if a != "--fold-yo"]
    root, lang, tsvs = argv[0], argv[1], argv[2:]
    print(f"{'file':34} {'files':>5} {'words':>6} {'WER%':>6} {'err':>4} {'startCap':>8} {'endMark':>8} {'sentF1':>7} {'commaF1':>8} {'caseF1':>7}")
    first = True
    for t in tsvs:
        s = score(root, lang, t, fold)
        if first:
            print(f"{'(reference text)':34} {s['files']:>5} {'':>6} {'':>6} {'':>4} {s['ref_start_cap']:>8.1f} {s['ref_end_mark']:>8.1f}")
            first = False
        print(f"{os.path.basename(t)[:34]:34} {s['files']:>5} {s['words']:>6} {s['wer']:>6.2f} {s['errors']:>4} {s['start_cap']:>8.1f} {s['end_mark']:>8.1f} {s['sent_f1']:>7.1f} {s['comma_f1']:>8.1f} {s['case_f1']:>7.1f}")


if __name__ == "__main__":
    main(sys.argv[1:])
