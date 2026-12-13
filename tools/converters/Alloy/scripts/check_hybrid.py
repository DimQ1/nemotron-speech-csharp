"""Python self-check of a built hybrid folder: preprocessor pieces vs their sources, then offline decode (greedy RNN-T through the shim, C# logic).
usage: check_hybrid.py <dir> [n_clips_per_lang]"""
import sys, os, json
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
import numpy as np, onnxruntime as ort, torch
from alloy.common import *
from alloy.gigaam import GigaAM

d = sys.argv[1]
n = int(sys.argv[2]) if len(sys.argv) > 2 else 5
PSRC = r"E:\Learn\nemotron-speech-csharp\work\parakeet-ultra\out\parakeet-ultra-onnx-fp32"
def opts(t):
    o = ort.SessionOptions(); o.intra_op_num_threads = t; o.log_severity_level = 3; return o
pre = ort.InferenceSession(os.path.join(d, "nemo128.onnx"), opts(4), providers=["CPUExecutionProvider"])
pre_p = ort.InferenceSession(os.path.join(PSRC, "nemo128.onnx"), opts(4), providers=["CPUExecutionProvider"])
enc = ort.InferenceSession(os.path.join(d, "encoder-model.onnx"), opts(10), providers=["CPUExecutionProvider"])
dec = ort.InferenceSession(os.path.join(d, "decoder_joint-model.onnx"), opts(1), providers=["CPUExecutionProvider"])
G = GigaAM(8)
vocab = {}
for line in open(os.path.join(d, "vocab.txt"), encoding="utf-8"):
    line = line.rstrip("\n"); p, i = line.rsplit(" ", 1); vocab[int(i)] = p
blank = [k for k, v in vocab.items() if v == "<blk>"][0]
nv = len(vocab)

def greedy(z):                         # z [T,320]
    s1 = np.zeros((2, 1, 640), np.float32); s2 = np.zeros((2, 1, 640), np.float32); last = blank; ids = []
    t = 0; emitted = 0
    while t < len(z):
        lg, _, n1, n2 = dec.run(None, {"encoder_outputs": z[t].reshape(1, 320, 1).astype(np.float32), "targets": np.array([[last]], np.int32),
                                       "target_length": np.array([1], np.int32), "input_states_1": s1, "input_states_2": s2})
        lg = lg.reshape(-1); tok = int(lg[:nv].argmax()); dur = int(lg[nv:].argmax())
        if tok != blank:
            ids.append(tok); s1, s2, last = n1, n2, tok; emitted += 1
        if dur > 0: t += dur; emitted = 0
        elif tok == blank or emitted >= 10: t += 1; emitted = 0
    txt = "".join(vocab[i] if not (vocab[i].startswith("<") and vocab[i].endswith(">")) else "" for i in ids).replace("\u2581", " ")
    return txt.strip()

res = {}
for lang in ("ru", "en"):
    names = clip_names("dev", lang)[:n]
    refs, hyp_h, hyp_g = [], [], []
    for nm in names:
        c = load_clip("dev", lang, nm); refs.append(c.ref)
        w = c.wav[None].astype(np.float32); wl = np.array([w.shape[1]], np.int64)
        f, fl = pre.run(None, {"waveforms": w, "waveforms_lens": wl})
        fp, flp = pre_p.run(None, {"waveforms": w, "waveforms_lens": wl})
        if nm == names[0]:
            x = torch.from_numpy(c.wav)[None]
            with torch.inference_mode():
                xp = torch.nn.functional.pad(x[None], (160, 160), mode="reflect")[0]
                gm = G.model.preprocessor.featurizer[0](xp)
                gm = torch.log(gm.clamp(1e-9, 1e9))
            print(lang, "feat", f.shape, fl, "P branch maxdiff", float(np.abs(f[:, :128] - fp).max()), "lens equal", int(fl[0]) == int(flp[0]),
                  "G branch maxdiff", float(np.abs(f[:, 128:] - gm.numpy()).max()), flush=True)
        o, ol = enc.run(None, {"audio_signal": f, "length": fl})
        hyp_h.append(greedy(o[0].T))
        hyp_g.append(G.decode(G.encode(c.wav), "raw"))
    res[lang] = (round(wer(refs, hyp_h)[0], 2), round(wer(refs, hyp_g)[0], 2))
    print(lang, "hybrid WER vs plain G WER (offline, %d clips)" % n, res[lang], flush=True)
    for r, h, g in list(zip(refs, hyp_h, hyp_g))[:2]:
        print("  REF", r, "\n  HYB", h, "\n  G  ", g)
