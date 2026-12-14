"""TitaNet front-end and export parity (section 12 of the speaker-identification spike). No pickle is loaded anywhere.

Reference for the numpy NeMo front end in spkid_common.SpeakerModel._titanet_features:
  NVIDIA's own FilterbankFeatures (nemo/collections/asr/parts/preprocessing/features.py from GitHub, text source, run with
     torch and stubs for the nemo imports) configured exactly as titanet-large.yaml (preprocessor block: n_fft 512, window
     400/160 hann, 80 mel, per_feature, dither 1e-5 which is off in eval mode, pad_to 16).
(The sherpa-onnx wheel was tried as a second reference and dropped: its bundled ONNX Runtime 1.17 loses to
C:\\Windows\\System32\\onnxruntime.dll and the process dies with 0xC0000005.)
Reported per model on real clips: max |feature difference| NeMo vs numpy, and the cosine of the embedding from the numpy
features vs from the NeMo features (same ONNX file).
  python -I titanet_parity.py --features F:/.../titanet/ref/features.py --clips N
"""
import argparse, importlib.util, sys, types
from pathlib import Path
import numpy as np
sys.path.insert(0, str(Path(__file__).parent))


def load_nemo_featurizer(path):
    import torch  # noqa
    for name in ("nemo", "nemo.collections", "nemo.collections.asr", "nemo.collections.asr.parts", "nemo.collections.asr.parts.preprocessing",
                 "nemo.collections.asr.parts.packed_sequence", "nemo.collections.asr.parts.preprocessing.perturb",
                 "nemo.collections.asr.parts.preprocessing.segment", "nemo.collections.common", "nemo.collections.common.parts",
                 "nemo.collections.common.parts.utils", "nemo.utils"):
        sys.modules[name] = types.ModuleType(name)
    sm = sys.modules
    sm["nemo.collections.asr.parts.packed_sequence"].PackedEncoderActivations = object
    sm["nemo.collections.asr.parts.packed_sequence"]._new_packed_encoder_activations = None
    sm["nemo.collections.asr.parts.preprocessing.perturb"].AudioAugmentor = object
    sm["nemo.collections.asr.parts.preprocessing.segment"].AudioSegment = object
    sm["nemo.collections.common.parts.utils"].build_module = None

    class _Log:
        def __getattr__(self, k): return lambda *a, **kw: None
    sm["nemo.utils"].logging = _Log()
    spec = importlib.util.spec_from_file_location("nemo_features", path)
    mod = importlib.util.module_from_spec(spec); spec.loader.exec_module(mod)
    return mod.FilterbankFeatures


def nemotron_mel_framing(m, w):
    """What SpeechLib.Providers `NemotronStreamingMel.Process` computes for ONE call over a whole utterance (prev sample 0, zero overlap
    of 256, 56 zero tail, frame t at padded[160t+56 : +400] zero-padded to 512), then the first len//160 frames and TitaNet's per-feature
    normalisation: shows that existing C# code plus ~15 lines of normalisation is the NeMo front end."""
    x = w.astype(np.float32); n = len(x)
    pre = np.concatenate([x[:1], x[1:] - 0.97 * x[:-1]])
    padded = np.concatenate([np.zeros(256, np.float32), pre, np.zeros(56, np.float32)])
    frames = (256 + n - 400) // 160 + 1
    win = m._win[56:456]
    idx = 56 + 160 * np.arange(frames)[:, None] + np.arange(400)[None]
    fr = np.zeros((frames, 512), np.float32); fr[:, :400] = padded[idx] * win[None]
    mel = np.log((np.abs(np.fft.rfft(fr, axis=1)) ** 2).astype(np.float32) @ m._mel.T + 2.0 ** -24)[: n // 160]
    return ((mel - mel.mean(0)) / (mel.std(0, ddof=1) + 1e-5)).T[None].astype(np.float32)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--features", required=True)
    ap.add_argument("--clips", type=int, default=12); ap.add_argument("--models", default="titanet_large,titanet_small")
    a = ap.parse_args()
    import torch
    import spkid_common as S
    FB = load_nemo_featurizer(a.features)
    fb = FB(sample_rate=16000, n_window_size=400, n_window_stride=160, window="hann", normalize="per_feature", n_fft=512, nfilt=80,
            dither=1e-5, pad_to=16, frame_splicing=1).eval()
    files = sorted((S.ROOT / "cv").glob("*/*.wav"))
    rng = np.random.default_rng(3)
    pick = [files[i] for i in rng.choice(len(files), a.clips, replace=False)]
    for name in a.models.split(","):
        m = S.SpeakerModel(name, 1)
        fdiff, cosv, fr_diff = [], [], []
        for fi in pick:
            w0 = S.speech_only(S.load_wav(fi))
            for sec in (1.5, 3.0, 5.0, None):
                if sec is not None and len(w0) < int(sec * 16000): continue
                w = w0 if sec is None else w0[: int(sec * 16000)]
                x, ln = m._titanet_features(w)
                with torch.no_grad():
                    ref, rl = fb(torch.from_numpy(w)[None], torch.tensor([len(w)]))
                n = int(rl[0]); ref = ref[0, :, :n].numpy()
                assert n == x.shape[2], (n, x.shape)
                fr_diff.append(float(np.abs(nemotron_mel_framing(m, w) - x).max()))
                fdiff.append(float(np.abs(ref - x[0, :, :n]).max()))
                e_np = m.sess.run([m.out_name], {"audio_signal": x, "length": ln})[0].reshape(-1)
                e_ref = m.sess.run([m.out_name], {"audio_signal": ref[None].astype(np.float32), "length": np.array([n], np.int64)})[0].reshape(-1)
                cosv.append(float(e_np @ e_ref / (np.linalg.norm(e_np) * np.linalg.norm(e_ref))))
        print(f"{name}: {len(fdiff)} inputs  max|feature diff| vs NeMo FilterbankFeatures: max {max(fdiff):.2e} median {np.median(fdiff):.2e}; "
              f"embedding cosine numpy-features vs NeMo-features: min {min(cosv):.8f}; "
              f"Nemotron-mel framing (one Process call, first len//160 frames) vs numpy port: max {max(fr_diff):.2e}", flush=True)


if __name__ == "__main__":
    main()
