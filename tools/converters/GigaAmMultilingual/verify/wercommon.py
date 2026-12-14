"""WerEval-identical normaliser + WER + clip iterator (copied from the earlier GigaAM-v4 evaluation helper)."""
import os, re, unicodedata
import soundfile as sf

_tag = re.compile(r"<[^>\s]+>")


def tokenize(text):
    t = _tag.sub(" ", text.lower())
    out = []
    cur = []
    for ch in t:
        if unicodedata.category(ch)[0] in ("L", "N"):
            cur.append(ch)
        elif cur:
            out.append("".join(cur))
            cur = []
    if cur:
        out.append("".join(cur))
    return out


def levenshtein(a, b):
    prev = list(range(len(b) + 1))
    for i in range(1, len(a) + 1):
        cur = [i] + [0] * len(b)
        for j in range(1, len(b) + 1):
            cur[j] = min(prev[j] + 1, cur[j - 1] + 1, prev[j - 1] + (0 if a[i - 1] == b[j - 1] else 1))
        prev = cur
    return prev[len(b)]


def wer(refs, hyps):
    err = n = 0
    for r, h in zip(refs, hyps):
        rt, ht = tokenize(r), tokenize(h)
        err += levenshtein(rt, ht)
        n += len(rt)
    return 100.0 * err / max(n, 1), err, n


def clips(directory, limit=None):
    names = sorted(f[:-4] for f in os.listdir(directory) if f.endswith(".wav"))
    if limit:
        names = names[:limit]
    for n in names:
        wav, sr = sf.read(os.path.join(directory, n + ".wav"), dtype="float32")
        assert sr == 16000, sr
        if wav.ndim > 1:
            wav = wav.mean(1)
        yield n, wav, open(os.path.join(directory, n + ".txt"), encoding="utf-8").read().strip()
