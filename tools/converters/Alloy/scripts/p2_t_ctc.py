"""Phase 2 step 1: T (Nemotron-3.5-Transcribe-30B-A4B) encoder + word-timestamp CTC head as a stand-alone recognizer.
usage: python -I p2_t_ctc.py <set> <lang[,lang..]> [--limit N] [--device cpu|cuda] [--dtype fp32|bf16] [--window LEFT RIGHT] [--out tsv]
Offline by default (whole clip, full attention); --window L R emulates the recognizer windows (left L s, right R s, step 0.32 s) like alloy.windows.
Greedy CTC over the 40 ms frames; the vocabulary is the head's SentencePiece pieces (blank = last class)."""
import os, sys, time, json, argparse
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
import numpy as np, torch
from alloy.common import clip_names, load_clip, wer
from alloy import tmodel

ap = argparse.ArgumentParser()
ap.add_argument("set"); ap.add_argument("langs")
ap.add_argument("--limit", type=int, default=None); ap.add_argument("--device", default="cpu")
ap.add_argument("--dtype", default="fp32"); ap.add_argument("--out", default=None)
ap.add_argument("--window", nargs=2, type=float, default=None)
ap.add_argument("--threads", type=int, default=None)
a = ap.parse_args()
if a.threads:
    torch.set_num_threads(a.threads)
dt = {"fp32": torch.float32, "bf16": torch.bfloat16}[a.dtype]
cfg, asr, wts, head, asr_norm = tmodel.load_t(dtype=dt, device=a.device)
fe = tmodel.feature_extractor()
vocab = cfg.ctc_timestamps["decoder_config"]["vocabulary"] if isinstance(cfg.ctc_timestamps, dict) else cfg.ctc_timestamps.decoder_config["vocabulary"]
BLANK = len(vocab)


@torch.inference_mode()
def encode(wav: np.ndarray):
    """-> asr encoder output (before asr_norm) [T80, 1280]"""
    f = fe([wav], sampling_rate=16000, return_tensors="pt", return_attention_mask=True)
    x, m = f["input_features"], f["attention_mask"]
    # per-feature normalisation over time as in Nemotron3_5TranscribeAudioModel.forward
    from transformers.models.nemotron3_5_transcribe.modeling_nemotron3_5_transcribe import normalize_per_feature
    pad = -x.shape[1] % 8
    if pad:
        x = torch.nn.functional.pad(x, (0, 0, 0, pad)); m = torch.nn.functional.pad(m, (0, pad))
    x = normalize_per_feature(x, m).to(a.device, dt)
    h = asr(x, m.to(a.device)).last_hidden_state
    return h[0]


@torch.inference_mode()
def ctc_logits(h):
    z = wts(h[None]).last_hidden_state
    return head(z.transpose(1, 2)).transpose(1, 2)[0]


def decode(logits):
    ids = logits.argmax(-1).cpu().numpy()
    out, prev = [], -1
    for i in ids:
        if i != prev and i != BLANK:
            out.append(vocab[i])
        prev = i
    return "".join(out).replace("▁", " ").strip()


def window_ids(wav, left, right, step=0.32, frame=1280):
    """CTC argmax ids of the committed 40 ms frames from buffered windows: every window runs encoder AND head (the head attends over its own window)."""
    from alloy.windows import windowed_encode
    def enc(w):
        return ctc_logits(encode(w)).argmax(-1).float().cpu().numpy()[:, None]
    return windowed_encode(enc, wav, frame, left=left, right=right, step=step, out_ratio=2)[:, 0].astype(int)


def collapse(ids):
    out, prev = [], -1
    for i in ids:
        if i != prev and i != BLANK:
            out.append(vocab[i])
        prev = i
    return "".join(out).replace("\u2581", " ").strip()


outf = open(a.out, "a", encoding="utf-8") if a.out else None
for lang in a.langs.split(","):
    names = clip_names(a.set, lang, a.limit)
    refs, hyps, secs, t0 = [], [], 0.0, time.time()
    for n in names:
        c = load_clip(a.set, lang, n)
        secs += len(c.wav) / 16000.0
        hyps.append(collapse(window_ids(c.wav, *a.window)) if a.window else decode(ctc_logits(encode(c.wav))))
        refs.append(c.ref)
        if outf:
            outf.write(f"{lang}/{n}.wav\t{hyps[-1]}\n")
    dtime = time.time() - t0
    w, e, nw = wer(refs, hyps)
    mode = f"window {a.window}" if a.window else "offline"
    print(f"{a.set} {lang}: T+CTC {mode} WER {w:.2f}% ({e}/{nw}) clips {len(names)} audio {secs:.0f}s wall {dtime:.0f}s RTF {dtime/secs:.3f} [{a.device} {a.dtype}]", flush=True)
    if outf:
        outf.flush()
