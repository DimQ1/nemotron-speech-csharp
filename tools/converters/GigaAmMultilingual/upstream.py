"""Loads GigaAM-Multilingual-v2 from a local download folder WITHOUT trust_remote_code and WITHOUT pickle.

The folder is the Hugging Face repo ``ai-sage/GigaAM-Multilingual-v2`` (``config.json``, ``model.safetensors``, the two SentencePiece
models, ``modeling_gigaam.py``). The upstream ``modeling_gigaam.py`` was reviewed line by line before this loader was written
(see README.md): it has no network access except ``transformers.cached_file`` (only reached through ``from_pretrained``, which this
loader does not call), no ``eval``/``exec``/``pickle``/``torch.load``, and one ``subprocess`` call (``ffmpeg``, only in its own
``load_audio``, never used here). The module is executed from its file path, so ``transformers`` must be installed (it imports
``PretrainedConfig``/``PreTrainedModel``), but no model is built through it.
"""
from __future__ import annotations

import importlib.util
import json
import sys
from pathlib import Path


def load_module(dl_dir: str | Path):
    spec = importlib.util.spec_from_file_location("modeling_gigaam", str(Path(dl_dir) / "modeling_gigaam.py"))
    module = importlib.util.module_from_spec(spec)
    sys.modules["modeling_gigaam"] = module
    spec.loader.exec_module(module)
    return module


def load_model(dl_dir: str | Path, device: str = "cpu"):
    """Returns (modeling_gigaam module, GigaAMDualASR in fp32 eval mode, load_state_dict result)."""
    import omegaconf
    from safetensors.torch import load_file

    dl = Path(dl_dir)
    mg = load_module(dl)
    cfg = omegaconf.OmegaConf.create(json.loads((dl / "config.json").read_text(encoding="utf-8"))["cfg"])
    for dec in cfg.decodings.values():
        dec.model_path = str(dl / Path(dec.model_path).name)
    model = mg.GigaAMDualASR(cfg)
    state = load_file(str(dl / "model.safetensors"), device="cpu")
    state = {(k[len("model."):] if k.startswith("model.") else k): v.float() for k, v in state.items()}
    result = model.load_state_dict(state, strict=False)
    if result.missing_keys or result.unexpected_keys:
        raise RuntimeError(f"state dict mismatch: missing {result.missing_keys[:5]}, unexpected {result.unexpected_keys[:5]}")
    model.default_language = None
    return mg, model.float().eval().to(device), result
