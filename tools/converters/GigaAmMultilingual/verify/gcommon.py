"""Shared helpers: load GigaAM-Multilingual-v2 from the safetensors (no pickle), WER normaliser, clip iterator."""
import importlib.util, json, sys, re, unicodedata, os
from pathlib import Path

ROOT = Path(os.environ.get("GIGAAM_WORK", Path(__file__).resolve().parent))
DL = Path(os.environ.get("GIGAAM_DL", ROOT / "dl"))
AUDIO = Path(os.environ.get("SPEECHLIB_TEST_AUDIO", "Test-Audio"))


def load_module():
    spec = importlib.util.spec_from_file_location("modeling_gigaam", str(DL / "modeling_gigaam.py"))
    mod = importlib.util.module_from_spec(spec)
    sys.modules["modeling_gigaam"] = mod
    spec.loader.exec_module(mod)
    return mod


def load_model(device="cpu"):
    import torch, omegaconf
    from safetensors.torch import load_file
    mg = load_module()
    cfg_json = json.load(open(DL / "config.json", encoding="utf-8"))["cfg"]
    cfg = omegaconf.OmegaConf.create(cfg_json)
    for name, dec in cfg.decodings.items():
        dec.model_path = str(DL / Path(dec.model_path).name)
    model = mg.GigaAMDualASR(cfg)
    sd = load_file(str(DL / "model.safetensors"), device="cpu")
    sd = {k[len("model."):] if k.startswith("model.") else k: v.float() for k, v in sd.items()}
    res = model.load_state_dict(sd, strict=False)
    model.default_language = None
    model = model.float().eval().to(device)
    return mg, model, res
