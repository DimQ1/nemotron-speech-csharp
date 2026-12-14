"""Does enrollment from OTHER clips identify the channels of the live StreamingDiarizer output?

1. Builds 4-speaker conversations (make_testset.build) from TEST clients of the CV17 subset. The conversation uses only
   clips that are NOT enrollment clips (ru: clips 4..8, en: the 2nd clip of a 2-clip client; the enrollment is
   clip 1..3 / clip 1).
2. Runs the Nemotron-3-Diarization INT8 step graph exactly as the live StreamingDiarizer (low_latency: chunk 9,
   right 4, FIFO 264, update 222) through the Python driver of tools/converters/NemotronDiarization (verified against
   the C# port to ~4e-6 there). Keeps the 10 ms probabilities, the 512-d chunk embeddings and the 80 ms frame probs.
3. For each diarizer channel c (arrival order), the "exclusive speech" is the audio of the frames where only channel c
   is above 0.5. After N s of it (N = 1, 2, 3, 5, 10) the speaker is identified among
   (a) the 4 people of the conversation, (b) 20 enrolled people (the 4 + 16 others)
   by cosine against the enrollment vectors of each candidate model (comparison point A) and by method B
   (Sortformer 512-d chunk embeddings averaged per channel with the probability as weight, enrollment built the same
   way from the enrollment clips run through the diarizer alone).
   Ground truth of a channel = the reference speaker owning most of its exclusive frames (purity reported).
  python conv_ident.py --models a,b --n-ru 8 --n-en 4 [--out conv_ident.json]
Env: DIAR_DIR (default <main checkout>/models/diarization/nemotron-3-diarization-onnx-int8)
"""
import argparse, json, os, random, sys
from pathlib import Path
import numpy as np
import soundfile as sf
HERE = Path(__file__).parent
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(HERE.parents[1] / "tools" / "converters" / "NemotronDiarization"))
import spkid_common as S
from eval_verification import split_of
import diar_common as dc
import make_testset as mt

DIAR_DIR = Path(os.environ.get("DIAR_DIR", "E:/Learn/nemotron-speech-csharp/models/diarization/nemotron-3-diarization-onnx-int8"))
NS = (1, 2, 3, 5, 10)
CHUNK, RC, FIFO, UPD = dc.STREAMING_MODES["low_latency"]


def diarize(dz: "dc.OnnxDiarizer", audio):
    """low_latency streaming; returns probs10 [T,8], chunk embeds [F,512], frame probs [F,8] (F 80 ms frames)."""
    mel = dz.mel(audio)
    st = dc.AoscState(dc.AoscConfig(fifo_len=FIFO, update_period=UPD), dz.silence)
    P, CE, P80 = [], [], []
    for ms, me, last in dc.streaming_schedule(len(audio), CHUNK, RC):
        feats = mel[ms:me]
        n_in = -(-feats.shape[0] // dc.SUB)
        n_chunk = n_in if last else CHUNK
        cached = st.cached(); nc = cached.shape[0]
        ce, p10, p80 = dz.run_step(feats, cached)
        st.update(ce[:n_chunk], p80)
        seg = p10[nc * dc.SUB:(nc + n_chunk) * dc.SUB]
        P.append(seg[: feats.shape[0]] if last else seg)
        CE.append(ce[:n_chunk]); P80.append(p80[nc:nc + n_chunk])
    return np.concatenate(P), np.concatenate(CE), np.concatenate(P80)


def enrol_vec_B(dz, audio):
    """Method B enrollment: run the clip(s) through the diarizer alone, weight chunk embeddings by the probability of the
    dominant channel."""
    _, ce, p80 = diarize(dz, audio)
    c = int(np.argmax(p80.sum(0)))
    w = p80[:, c]
    return (ce * w[:, None]).sum(0) / (w.sum() + 1e-9)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--models", default="campplus_zh_en_adv,wespeaker_resnet34,titanet_small")
    ap.add_argument("--n-ru", type=int, default=8); ap.add_argument("--n-en", type=int, default=4)
    ap.add_argument("--snr", type=float, default=None, help="add pink noise at this SNR (dB) to the conversation; enrollment stays clean")
    ap.add_argument("--no-b", action="store_true", help="skip comparison point B (Sortformer 512-d) and reuse the cached conv/<name>_diar.npz when present (the TitaNet study)")
    ap.add_argument("--out", default=str(S.ROOT / "conv_ident.json")); ap.add_argument("--threads", type=int, default=4)
    a = ap.parse_args()
    sel = json.load(open(S.ROOT / "cv" / "selected.json")); cross = set(sel["cross"])
    byc = {"ru": {}, "en": {}}
    for lang in byc:
        for f in sorted((S.ROOT / "cv" / lang).glob("*.wav"), key=lambda p: (p.stem.split("_")[0], int(p.stem.split("_")[1]))):
            c = f.stem.split("_")[0]
            if c in cross or split_of(c) != "test": continue
            byc[lang].setdefault(c, []).append(f)
    n_enrol = {"ru": 3, "en": 1}
    byc["ru"] = {c: f for c, f in byc["ru"].items() if len(f) >= 8}
    byc["en"] = {c: f for c, f in byc["en"].items() if len(f) >= 2}
    (S.ROOT / "conv").mkdir(exist_ok=True)
    dz = None
    models = {m: S.SpeakerModel(m, a.threads) for m in a.models.split(",")}
    embs = {m: np.load(S.EMB / f"{m}.npz") for m in models}
    rng = random.Random(7)
    results = []
    plan = [("ru", i) for i in range(a.n_ru)] + [("en", i) for i in range(a.n_en)]
    enrolB = {}
    for lang, i in plan:
        pool = byc[lang]
        conv_files = {c: f[n_enrol[lang]:] for c, f in pool.items()}
        audio, rttm, vad, chosen = mt.build(lang, conv_files, rng, 4, 100.0)
        if a.snr is not None:
            from eval_ident import pink_noise
            audio = (audio + pink_noise(len(audio), np.random.default_rng(100 + i)) * np.sqrt(np.mean(audio ** 2)) * 10 ** (-a.snr / 20)).astype(np.float32)
        name = f"cv_{lang}_{i:02d}" + (f"_snr{a.snr:g}" if a.snr is not None else "")
        sf.write(S.ROOT / "conv" / f"{name}.wav", audio, S.SR, subtype="PCM_16")
        dnpz = S.ROOT / "conv" / f"{name}_diar.npz"
        if a.no_b and dnpz.exists():
            z = np.load(dnpz); P, CE, P80 = z["P"], z["CE"], z["P80"]
        else:
            if dz is None: dz = dc.OnnxDiarizer(DIAR_DIR / "diar_step.int8.onnx", DIAR_DIR / "diar_frontend.onnx", threads=a.threads)
            P, CE, P80 = diarize(dz, audio)
            np.savez_compressed(dnpz, P=P, CE=CE, P80=P80)
        T = len(P)
        ref = np.zeros((T, 4), bool)
        for st, du, s in vad:
            ref[int(st * 100):int((st + du) * 100), s] = True
        act = P[:, :] > 0.5  # [T, 8]
        # library: the 4 people + 16 other test clients of that language
        others = rng.sample([c for c in pool if c not in chosen], min(16, len(pool) - 4))
        lib_ids = list(chosen) + others
        def enrol_vec(m):
            z = embs[m]
            return {c: S.l2n(S.l2n(np.stack([z[f"{lang}/{f.stem}"] for f in pool[c][:n_enrol[lang]]])).mean(0)) for c in lib_ids}
        EV = {m: enrol_vec(m) for m in models}
        if not a.no_b:
            for c in lib_ids:
                key = (lang, c)
                if key not in enrolB:
                    enrolB[key] = enrol_vec_B(dz, np.concatenate([mt.trim(S.load_wav(f)) for f in pool[c][:n_enrol[lang]]]))
            EB = np.stack([enrolB[(lang, c)] for c in lib_ids]); EBmu = EB.mean(0)
        for ch in range(8):
            excl = act[:, ch] & (act.sum(1) == 1)
            if excl.sum() < 100: continue
            fr = np.nonzero(excl)[0]
            truth = np.bincount(np.nonzero(ref[fr])[1], minlength=4) if ref[fr].any() else np.zeros(4, int)
            owner = int(truth.argmax()); purity = float(truth[owner] / max(1, ref[fr].any(1).sum()))
            row = dict(conv=name, lang=lang, channel=ch, exclusive_s=len(fr) / 100, owner=owner, purity=round(purity, 3), id={})
            for n in NS:
                k = n * 100
                if len(fr) < k: continue
                sel_fr = fr[:k]
                t_end = (sel_fr[-1] + 1) / 100  # when N s of its exclusive speech had been observed
                seg = np.concatenate([audio[f * 160:(f + 1) * 160] for f in sel_fr])
                r = {"t_end_s": round(float(t_end), 2)}
                for m, mod in models.items():
                    e = S.l2n(mod.embed(seg))
                    s = np.array([float(e @ EV[m][c]) for c in lib_ids])
                    r[m] = dict(top4=int(np.argmax(s[:4]) == owner), top20=int(np.argmax(s) == owner), top_score=round(float(s.max()), 3), margin=round(float(np.sort(s)[-1] - np.sort(s)[-2]), 3),
                                score_true=round(float(s[owner]), 3),
                                top_other=round(float(np.delete(s, owner).max()), 3))  # best wrong person: the score of a channel whose speaker is NOT enrolled
                if a.no_b:
                    row["id"][str(n)] = r; continue
                # method B: probability-weighted mean of the 512-d chunk embeddings over the same exclusive frames (80 ms grid)
                f80 = np.unique(sel_fr // 8)
                f80 = f80[f80 < len(CE)]
                w = P80[f80, ch]
                v = (CE[f80] * w[:, None]).sum(0) / (w.sum() + 1e-9)
                sb = S.l2n(EB - EBmu) @ S.l2n(v - EBmu)
                r["sortformer512"] = dict(top4=int(np.argmax(sb[:4]) == owner), top20=int(np.argmax(sb) == owner), score_true=round(float(sb[owner]), 3), top_score=round(float(sb.max()), 3), top_other=round(float(np.delete(sb, owner).max()), 3))
                row["id"][str(n)] = r
            results.append(row)
        print(name, "channels", sum(1 for r in results if r["conv"] == name), "chosen", len(chosen), flush=True)
    json.dump(results, open(a.out, "w"), indent=1)


if __name__ == "__main__":
    main()
