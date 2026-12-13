"""Fetch only some tensors of a huge safetensors file from the Hugging Face hub by HTTP range requests (no pickle, no full download).
usage: python -I p2_fetch_safetensors_subset.py <url of model.safetensors> <out.safetensors> <tensor-name prefix> [<prefix> ...]
The header (first 8 bytes = JSON length, then JSON) is read first; the wanted tensors are fetched in contiguous ranges and written to a new
safetensors file with the same tensor names.."""
import json, os, struct, sys, time, urllib.request

url, out = sys.argv[1], sys.argv[2]
prefixes = sys.argv[3:]
UA = {"User-Agent": "alloy-fetch"}


def rng(a, b, tries=6):
    for t in range(tries):
        try:
            req = urllib.request.Request(url, headers={**UA, "Range": f"bytes={a}-{b}"})
            with urllib.request.urlopen(req, timeout=120) as r:
                d = r.read()
            if len(d) != b - a + 1:
                raise IOError(f"short read {len(d)} != {b - a + 1}")
            return d
        except Exception as e:  # noqa: BLE001
            if t == tries - 1:
                raise
            print("retry", a, e, flush=True)
            time.sleep(3 * (t + 1))


n = struct.unpack("<Q", rng(0, 7))[0]
hdr = json.loads(rng(8, 8 + n - 1).decode("utf-8"))
base = 8 + n
hdr.pop("__metadata__", None)
want = sorted(((k, v) for k, v in hdr.items() if any(k.startswith(p) for p in prefixes)), key=lambda kv: kv[1]["data_offsets"][0])
total = sum(v["data_offsets"][1] - v["data_offsets"][0] for _, v in want)
print(f"{len(want)} tensors, {total / 1e9:.3f} GB", flush=True)
newh, off = {}, 0
for k, v in want:
    sz = v["data_offsets"][1] - v["data_offsets"][0]
    newh[k] = {"dtype": v["dtype"], "shape": v["shape"], "data_offsets": [off, off + sz]}
    off += sz
hb = json.dumps(newh, separators=(",", ":")).encode("utf-8")
hb += b" " * ((8 - len(hb) % 8) % 8)
with open(out, "wb") as f:
    f.write(struct.pack("<Q", len(hb)))
    f.write(hb)
    done = 0
    CH = 64 << 20
    i = 0
    while i < len(want):
        a = want[i][1]["data_offsets"][0]
        j = i
        while j + 1 < len(want) and want[j + 1][1]["data_offsets"][0] == want[j][1]["data_offsets"][1] and want[j + 1][1]["data_offsets"][1] - a <= CH:
            j += 1
        b = want[j][1]["data_offsets"][1]
        f.write(rng(base + a, base + b - 1))
        done += b - a
        print(f"{done / 1e9:.3f}/{total / 1e9:.3f} GB", flush=True)
        i = j + 1
print("done", out)
