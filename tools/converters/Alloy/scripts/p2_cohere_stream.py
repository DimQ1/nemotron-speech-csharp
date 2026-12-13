"""Phase 2 step 0в: Cohere Transcribe 2 in recognizer-style buffered windows (left L s, right R s, step 0.32 s).
Every step the AED decodes the whole window [ws, t] (one encoder pass), the CTC/boundary heads time the words of that transcript, and the
words whose time lies in the commit zone (after the last committed word, ending before t - R) are appended to the committed text.
usage: python -I p2_cohere_stream.py <model dir> <set> <lang[,..]> [--left 5] [--right 1] [--step 0.32] [--limit N] [--device cpu|cuda]
                                      [--timing 10ms|80ms] [--prefix] [--out tsv]
--prefix: the committed words inside the window are forced as the start of the decoder output (cheap parallel pass), the AED only decodes the rest."""
import os, sys, time, argparse
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
import numpy as np, torch
from alloy.common import clip_names, load_clip, wer, tokenize

ap = argparse.ArgumentParser()
ap.add_argument("model"); ap.add_argument("set"); ap.add_argument("langs")
ap.add_argument("--left", type=float, default=5.0); ap.add_argument("--right", type=float, default=1.0)
ap.add_argument("--step", type=float, default=0.32); ap.add_argument("--limit", type=int, default=None)
ap.add_argument("--device", default="cpu"); ap.add_argument("--dtype", default="fp32")
ap.add_argument("--timing", default="10ms"); ap.add_argument("--prefix", action="store_true")
ap.add_argument("--out", default=None); ap.add_argument("--threads", type=int, default=None)
ap.add_argument("--tol", type=float, default=0.05)
ap.add_argument("--dump", default=None, help="jsonl of the decoded windows (plan + words with times) for p2_cohere_commit.py; skips the built-in commit")
a = ap.parse_args()
if a.threads:
    torch.set_num_threads(a.threads)
from transformers import AutoModelForSpeechSeq2Seq, AutoProcessor
dt = {"fp32": torch.float32, "bf16": torch.bfloat16, "fp16": torch.float16}[a.dtype]
proc = AutoProcessor.from_pretrained(a.model)
model = AutoModelForSpeechSeq2Seq.from_pretrained(a.model, dtype=dt).to(a.device).eval()
SR = 16000
FR = 1280
T = {"enc": 0.0, "dec": 0.0, "align": 0.0, "n": 0}


def decode_windows(ws_list, lang: str, bs: int = 24):
    """batched AED decode of independent windows -> per window a list of (word, start, end) seconds relative to the window"""
    res = []
    for k in range(0, len(ws_list), bs):
        b = ws_list[k:k + bs]
        inp = proc.apply_transcription_request(b, language=[lang] * len(b)).to(a.device, dtype=dt)
        flag = {"return_alignment_logits": True} if a.timing == "10ms" else {"return_word_timestamp_logits": True}
        t0 = time.time()
        with torch.inference_mode():
            out = model.generate(**inp, **flag, max_new_tokens=160, max_length=None)
        if a.device == "cuda":
            torch.cuda.synchronize()
        T["dec"] += time.time() - t0
        txt = proc.decode(out.sequences, skip_special_tokens=True)
        t0 = time.time()
        ts = proc.align_word_timestamps(txt, out.alignment_logits, inp["attention_mask"], language=lang, audio_chunk_index=inp["audio_chunk_index"])
        T["align"] += time.time() - t0
        T["n"] += len(b)
        for r in ts:
            res.append([(c["text"], c["timestamp"][0], c["timestamp"][1]) for c in r["chunks"]])
    return res


def stream(wav: np.ndarray, lang: str):
    """windows depend only on time (ws = frame-aligned safe_end - left), so all windows of a clip are decoded as one batch, then the commit pass runs in order"""
    n = len(wav)
    step_s, right_s, left_s = int(a.step * SR), int(a.right * SR), int(a.left * SR)
    plan, t = [], 0
    while True:
        t = min(n, t + step_s)
        flush = t >= n
        safe = t if flush else t - right_s
        ws = max(0, (safe - left_s) // FR * FR)
        if flush or safe > 0:
            plan.append((ws, t, safe, flush))
        if flush:
            break
    wl = decode_windows([wav[ws:t] for ws, t, _, _ in plan], lang)
    if a.dump:
        return plan, wl
    cw, boundary, first = [], 0.0, None
    for (ws, t, safe, flush), words in zip(plan, wl):
        new = []
        for w, s, e in words:
            s, e = s + ws / SR, e + ws / SR
            if s < boundary - a.tol:
                continue
            if not flush and e > safe / SR:
                break
            new.append((w, s, e))
        if new:
            if first is None:
                first = t / SR
            cw += new
            boundary = new[-1][2]
    return " ".join(w for w, _, _ in cw), first


outf = open(a.out, "a", encoding="utf-8") if a.out else None
for lang in a.langs.split(","):
    names = clip_names(a.set, lang, a.limit)
    refs, hyps, secs, t0 = [], [], 0.0, time.time()
    T.update(enc=0.0, dec=0.0, align=0.0, n=0)
    for nm in names:
        c = load_clip(a.set, lang, nm)
        secs += len(c.wav) / SR
        if a.dump:
            import json
            plan, wl = stream(c.wav, lang)
            with open(a.dump, "a", encoding="utf-8") as df:
                df.write(json.dumps({"lang": lang, "clip": nm, "n": len(c.wav), "plan": plan, "words": wl}, ensure_ascii=False) + "\n")
            continue
        h, _ = stream(c.wav, lang)
        hyps.append(h); refs.append(c.ref)
        if outf:
            outf.write(f"{lang}/{nm}.wav\t{h}\n")
    wall = time.time() - t0
    if a.dump:
        print(f"{a.set} {lang}: dumped {len(names)} clips, audio {secs:.0f}s, wall {wall:.0f}s (generate {T['dec']:.0f}s align {T['align']:.0f}s steps {T['n']}) [{a.device} {a.dtype}]", flush=True)
        continue
    w, e, nw = wer(refs, hyps)
    print(f"{a.set} {lang}: stream L{a.left} R{a.right} step {a.step} {a.timing}{' prefix' if a.prefix else ''} WER {w:.2f}% ({e}/{nw}) clips {len(names)} audio {secs:.0f}s wall {wall:.0f}s RTF {wall/secs:.3f}"
          f" | generate {T['dec']:.0f}s align {T['align']:.0f}s steps {T['n']} [{a.device} {a.dtype}]", flush=True)
    if outf:
        outf.flush()
