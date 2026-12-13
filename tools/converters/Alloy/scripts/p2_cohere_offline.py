"""Phase 2 step 0в: Cohere Transcribe 2 (Nano / 2B) offline WER on CV17 sets, with the WerEval normaliser.
usage: python -I p2_cohere_offline.py <model dir> <set: test|dev|cal> <lang[,lang..]> [--limit N] [--device cpu|cuda] [--dtype fp32|bf16] [--mode verbatim|clean] [--bs 8] [--out tsv] [--auto]
Hypotheses go to --out (relative path <TAB> text, same format as WerEval --hyp-out).  Prints WER, errors, wall time and RTF per language."""
import os, sys, time, argparse
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
import numpy as np, torch
from alloy.common import clip_names, load_clip, wer

ap = argparse.ArgumentParser()
ap.add_argument("model"); ap.add_argument("set"); ap.add_argument("langs")
ap.add_argument("--limit", type=int, default=None); ap.add_argument("--device", default="cpu")
ap.add_argument("--dtype", default="fp32"); ap.add_argument("--mode", default="verbatim")
ap.add_argument("--bs", type=int, default=8); ap.add_argument("--out", default=None)
ap.add_argument("--auto", action="store_true", help="language=None (auto detection)")
ap.add_argument("--threads", type=int, default=None)
a = ap.parse_args()
if a.threads:
    torch.set_num_threads(a.threads)
from transformers import AutoModelForSpeechSeq2Seq, AutoProcessor
dt = {"fp32": torch.float32, "bf16": torch.bfloat16, "fp16": torch.float16}[a.dtype]
proc = AutoProcessor.from_pretrained(a.model)
model = AutoModelForSpeechSeq2Seq.from_pretrained(a.model, dtype=dt).to(a.device).eval()
outf = open(a.out, "a", encoding="utf-8") if a.out else None
for lang in a.langs.split(","):
    names = clip_names(a.set, lang, a.limit)
    clips = [load_clip(a.set, lang, n) for n in names]
    hyps, secs, t0 = [], sum(len(c.wav) for c in clips) / 16000.0, time.time()
    for i in range(0, len(clips), a.bs):
        b = clips[i:i + a.bs]
        inp = proc.apply_transcription_request([c.wav for c in b], language=None if a.auto else [lang] * len(b), transcript_mode=a.mode)
        inp = inp.to(a.device, dtype=dt)
        with torch.inference_mode():
            out = model.generate(**inp)
        txt = proc.decode(out, skip_special_tokens=True, audio_chunk_index=inp["audio_chunk_index"])
        hyps += list(txt)
    dtime = time.time() - t0
    w, e, n = wer([c.ref for c in clips], hyps)
    print(f"{a.set} {lang}: WER {w:.2f}% ({e}/{n}) clips {len(clips)} audio {secs:.0f}s wall {dtime:.0f}s RTF {dtime/secs:.3f} [{a.device} {a.dtype} {a.mode}{' auto' if a.auto else ''}]", flush=True)
    if outf:
        for c, h in zip(clips, hyps):
            outf.write(f"{lang}/{c.name}.wav\t{h.replace(chr(9), ' ').replace(chr(10), ' ')}\n")
        outf.flush()
