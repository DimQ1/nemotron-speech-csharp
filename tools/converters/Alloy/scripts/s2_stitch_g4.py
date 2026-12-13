"""Stitch test, GigaAM anchor, SEVERAL splice depths and/or a deeper target. Each pair "L:l" = Parakeet layer L -> GigaAM stage-1 layer l (80 ms grid),
or "L:s2.j" = Parakeet layer L -> GigaAM stage-2 layer j (40 ms grid, 768 wide; two target frames per Parakeet frame). One ridge adapter per pair
(fitted on fit_langs CAL), override = alpha*G + (1-alpha)*adapter.
usage: s2_stitch_g4.py <pairs e.g. 11:5,19:10> <ctx> <lam> <alphas> [limit] [fit_langs=en] [eval_langs=en]"""
import sys, os, json
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
import numpy as np, torch
from alloy.common import *
from alloy import acts, fuse
from alloy.gigaam import GigaAM

pairs_arg = sys.argv[1].split(",")
ctx, lam = int(sys.argv[2]), float(sys.argv[3])
alphas = [float(a) for a in sys.argv[4].split(",")]
limit = int(sys.argv[5]) if len(sys.argv) > 5 and sys.argv[5] != "0" else None
fit_langs = (sys.argv[6] if len(sys.argv) > 6 else "en").split(",")
eval_langs = (sys.argv[7] if len(sys.argv) > 7 else "en").split(",")
FIT_SETS = os.environ.get("FIT_SETS", "cal").split(",")
EVAL_SETS = os.environ.get("EVAL_SETS", "dev").split(",")
G = GigaAM(int(os.environ.get("NT", "10")))
enc = G.model.encoder.encoder
specs = []
for p in pairs_arg:
    L, t = p.split(":")
    if t.startswith("s2."):
        specs.append((int(L), "s2", int(t[3:]), enc.encoders[2].layers[int(t[3:])], 768, 2))
    else:
        specs.append((int(L), "s1", int(t), enc.encoders[1].layers[int(t)], 1024, 1))
state = {}
def make_hook(i):
    def hook(m, inp, o):
        if state.get("ovr") is None or state["ovr"][i] is None: return None
        t = state["ovr"][i]; T = o.shape[1]
        if t.shape[1] < T: t = torch.cat([t, t[:, -1:].repeat(1, T - t.shape[1], 1)], 1)
        return t[:, :T]
    return hook
for i, s in enumerate(specs):
    s[3].register_forward_hook(make_hook(i))
cap = {}
def make_cap(i):
    def hook(m, inp, o):
        cap[i] = (o[0] if isinstance(o, tuple) else o)[0].detach().numpy().copy()
    return hook
for i, s in enumerate(specs):
    s[3].register_forward_hook(make_cap(i))

def target_tag(s): return f"GS{s[2]}" if s[1] == "s1" else None

# CAL pairs: Parakeet frames stacked, target = G frames of that layer. Stage-2 targets are not in the store: extract them on the fly from CAL audio.
def trunk_acts(which, lang, L): return acts.Acts(which, lang, f"P{L}")
def target_frames(which, lang, name, j, i, s):
    if s[1] == "s1" and s[2] in (5, 8, 10):
        return acts.Acts(which, lang, target_tag(s)).clip(j)
    G.encode(load_clip(which, lang, name).wav, None)
    return cap[i]

adapters = []
for i, s in enumerate(specs):
    L, kind, l, _, dz, ratio = s
    acc = fuse.CovAccumulator(1024 * (2 * ctx + 1), dz * ratio)
    for which, lang in [(w, lg) for lg in fit_langs for w in FIT_SETS]:
        ap = trunk_acts(which, lang, L)
        for j, name in enumerate(ap.names):
            x = fuse.stack_context(ap.clip(j), ctx, ratio=1)
            z = target_frames(which, lang, name, j, i, s)
            if ratio == 2:                                  # two 40 ms frames per 80 ms frame -> one 1536-d target row
                T2 = (len(z) // 2) * 2; z = z[:T2].reshape(T2 // 2, 2 * dz)
            T = min(len(x), len(z)); acc.update(x[:T], z[:T])
    a, b, ev = fuse.ridge(acc, lam)
    mx_, mz_, cxx_, czx_, czz_ = acc.centered()
    stretch = os.environ.get("STRETCH", "none")
    if stretch == "diag":      # restore the variance the regression to the mean took away (per dimension, closed form)
        sc = np.sqrt(np.diag(czz_) / np.maximum(np.diag(a @ cxx_ @ a.T), 1e-12)).clip(1.0, 3.0)
    elif stretch.startswith("g:"):
        sc = np.full(len(b), float(stretch[2:]))
    else:
        sc = np.ones(len(b))
    adapters.append((a, b, sc.astype(np.float32), mz_.astype(np.float32))); print(f"  stretch {stretch}: mean scale {sc.mean():.3f}", flush=True)
    print(f"pair {pairs_arg[i]} cal explained {ev:.3f}", flush=True)

res = {"pairs": pairs_arg, "ctx": ctx, "lam": lam, "fit": fit_langs}
for lang in eval_langs:
    items = [(w, n, k) for w in EVAL_SETS for k, n in enumerate(clip_names(w, lang, limit))]
    hyps = {al: [] for al in alphas}
    for j_ in range(len(items)):
        w_, name, j = items[j_]; c = load_clip(w_, lang, name)
        est = []
        G.encode(c.wav, None)                              # plain pass: G's own taps (alpha > 0 needs them)
        own = {i: cap[i] for i in range(len(specs))}
        for i, s in enumerate(specs):
            ap = trunk_acts(w_, lang, s[0])
            x = fuse.stack_context(ap.clip(j), ctx, ratio=1)
            z = x @ adapters[i][0].T + adapters[i][1]
            z = adapters[i][3] + (z - adapters[i][3]) * adapters[i][2]
            if s[5] == 2: z = z.reshape(-1, 2, s[4]).reshape(-1, s[4])
            est.append(z.astype(np.float32))
        for al in alphas:
            state["ovr"] = [torch.from_numpy((al * own[i] + (1 - al) * est[i][:len(own[i])] if len(est[i]) >= len(own[i])
                                              else al * own[i][:len(est[i])] + (1 - al) * est[i]).astype(np.float32))[None] if al < 1 else None
                            for i in range(len(specs))]
            hyps[al].append(G.decode(G.encode(c.wav, None), "raw"))
        state["ovr"] = None
    refs = [load_clip(w_, lang, n).ref for w_, n, _ in items]
    for al in alphas: res[f"{lang}_alpha{al}"] = round(wer(refs, hyps[al])[0], 2)
    print(json.dumps(res), flush=True)
