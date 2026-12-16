#!/usr/bin/env python3
"""Rewrite a GGUF file without selected tensors (a real, verified size win).

A speech-LLM decoder GGUF can carry tensors the runtime never loads. For
Nemotron-3.5-Transcribe the upstream llama.cpp path reports the whole MTP block
(`blk.52.*`: a full MoE layer plus its attention, ~0.77 GB) as unused and
ignores it:

    model has unused tensor blk.52.ffn_up_exps.weight ... -- ignoring

Dropping those tensors shrinks the decoder without touching a weight that is read
at inference time, so transcripts must stay identical. This tool rewrites the
container (magic, metadata, tensor index, aligned data section) and copies every
kept tensor byte for byte. Tensor sizes come from the offsets the file records,
so no ggml type table is needed and new quantisation types just work.

  python strip_gguf_tensors.py --input decoder.gguf --output decoder-nomtp.gguf \\
      --drop-prefix blk.52. --dry-run
"""
import argparse
import os
import struct
import sys

T_STRING, T_ARRAY = 8, 9
SCALAR = {0: "<B", 1: "<b", 2: "<H", 3: "<h", 4: "<I", 5: "<i", 6: "<f", 7: "<?", 10: "<Q", 11: "<q", 12: "<d"}


class Reader:
    def __init__(self, f):
        self.f = f

    def raw(self, n):
        b = self.f.read(n)
        if len(b) != n:
            raise EOFError("truncated GGUF")
        return b

    def u32(self):
        return struct.unpack("<I", self.raw(4))[0]

    def u64(self):
        return struct.unpack("<Q", self.raw(8))[0]

    def string(self):
        return self.raw(self.u64()).decode("utf-8", "replace")

    def value(self, vtype):
        if vtype in SCALAR:
            return struct.unpack(SCALAR[vtype], self.raw(struct.calcsize(SCALAR[vtype])))[0]
        if vtype == T_STRING:
            return self.string()
        if vtype == T_ARRAY:
            etype = self.u32()
            return (etype, [self.value(etype) for _ in range(self.u64())])
        raise SystemExit(f"unknown GGUF metadata value type {vtype}")


def write_value(out, vtype, value):
    if vtype in SCALAR:
        out.write(struct.pack(SCALAR[vtype], value))
    elif vtype == T_STRING:
        b = value.encode("utf-8")
        out.write(struct.pack("<Q", len(b)) + b)
    elif vtype == T_ARRAY:
        etype, items = value
        out.write(struct.pack("<I", etype) + struct.pack("<Q", len(items)))
        for item in items:
            write_value(out, etype, item)
    else:
        raise SystemExit(f"cannot write GGUF metadata value type {vtype}")


def align(n, a):
    return (n + a - 1) // a * a


# ggml type -> (elements per block, bytes per block), for the types this converter
# needs when it re-encodes unused tensors at a lower precision.
BLOCK = {
    0: (1, 4),      # F32
    1: (1, 2),      # F16
    2: (32, 18),    # Q4_0
    8: (32, 34),    # Q8_0
    20: (32, 18),   # IQ4_NL
    30: (1, 2),     # BF16
    39: (32, 17),   # MXFP4
    41: (128, 18),  # Q1_0
    42: (64, 18),   # Q2_0
}


def payload_bytes(dims, ttype):
    """Bytes of tensor data for a given ggml type; the innermost dim must divide the block."""
    per_block, block_bytes = BLOCK[ttype]
    if dims[0] % per_block:
        return None
    count = 1
    for d in dims:
        count *= d
    return count // per_block * block_bytes



def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", required=True)
    ap.add_argument("--output", required=True)
    ap.add_argument("--drop-prefix", action="append", default=[], help="tensor name prefix to drop (repeatable)")
    ap.add_argument("--shrink-prefix", action="append", default=[],
                    help="tensor name prefix to re-encode as zeros in --shrink-type (repeatable)")
    ap.add_argument("--shrink-type", type=int, default=41, help="ggml type for shrunk tensors (41 = Q1_0, 42 = Q2_0)")
    ap.add_argument("--dry-run", action="store_true")
    a = ap.parse_args()
    if not a.drop_prefix and not a.shrink_prefix:
        raise SystemExit("pass --drop-prefix and/or --shrink-prefix")

    size = os.path.getsize(a.input)
    with open(a.input, "rb") as f:
        r = Reader(f)
        if r.raw(4) != b"GGUF":
            raise SystemExit("not a GGUF file")
        version = r.u32()
        if version != 3:
            raise SystemExit(f"unsupported GGUF version {version} (this tool writes 3)")
        n_tensors = r.u64()
        n_kv = r.u64()
        kvs, alignment = [], 32
        for _ in range(n_kv):
            key = r.string()
            vtype = r.u32()
            value = r.value(vtype)
            kvs.append((key, vtype, value))
            if key == "general.alignment":
                alignment = value
        infos = []
        for _ in range(n_tensors):
            name = r.string()
            dims = [r.u64() for _ in range(r.u32())]
            infos.append({"name": name, "dims": dims, "type": r.u32(), "offset": r.u64()})
        data_start = align(f.tell(), alignment)

    # Tensor spans come from the recorded offsets: the data section is dense and
    # every tensor starts on an alignment boundary.
    order = sorted(infos, key=lambda t: t["offset"])
    for i, t in enumerate(order):
        end = order[i + 1]["offset"] if i + 1 < len(order) else size - data_start
        t["span"] = end - t["offset"]
        if t["span"] <= 0:
            raise SystemExit(f"{t['name']}: non-positive span, the data section is not dense")

    keep = [t for t in infos if not any(t["name"].startswith(p) for p in a.drop_prefix)]
    drop = [t for t in infos if t not in keep]
    if not drop and not a.shrink_prefix:
        raise SystemExit("nothing matched --drop-prefix/--shrink-prefix")
    dropped = sum(t["span"] for t in drop)
    print(f"{len(infos)} tensors in {size/1e9:.2f} GB; alignment {alignment}")
    if drop:
        print(f"drop {len(drop)} tensors: {dropped/1e9:.3f} GB")
        for t in sorted(drop, key=lambda t: -t["span"])[:6]:
            print(f"   {t['span']/1e6:8.1f} MB  {t['name']}")
    shrunk = 0
    for t in keep:
        if not any(t["name"].startswith(p) for p in a.shrink_prefix):
            continue
        new = payload_bytes(t["dims"], a.shrink_type) if a.shrink_type else None
        if a.shrink_type == 0:
            options = [(payload_bytes(t["dims"], ty), ty) for ty in BLOCK]
            options = [(n, ty) for n, ty in options if n is not None]
            new, chosen = min(options) if options else (None, None)
            if new is not None:
                t["new_type"] = chosen
        elif new is not None:
            t["new_type"] = a.shrink_type
        if new is None or new >= t["span"]:
            print(f"   skip {t['name']}: no smaller type fits dims {t['dims']}")
            continue
        t["new_span"] = new
        shrunk += t["span"] - new
        print(f"   {t['span']/1e6:8.1f} -> {new/1e6:6.1f} MB  type {t['new_type']:2d}  {t['name']}")
    print(f"keep {len(keep)} tensors: {(size - data_start - dropped - shrunk)/1e9:.2f} GB of data")
    if a.dry_run:
        print(f"would write about {(size - dropped - shrunk)/1e9:.2f} GB")
        return

    offsets, pos = {}, 0
    for t in keep:
        offsets[t["name"]] = pos
        pos = align(pos + t.get("new_span", t["span"]), alignment)

    with open(a.output, "wb") as out:
        out.write(b"GGUF")
        out.write(struct.pack("<IQQ", 3, len(keep), len(kvs)))
        for key, vtype, value in kvs:
            b = key.encode("utf-8")
            out.write(struct.pack("<Q", len(b)) + b)
            out.write(struct.pack("<I", vtype))
            write_value(out, vtype, value)
        for t in keep:
            b = t["name"].encode("utf-8")
            out.write(struct.pack("<Q", len(b)) + b)
            out.write(struct.pack("<I", len(t["dims"])))
            for d in t["dims"]:
                out.write(struct.pack("<Q", d))
            out.write(struct.pack("<I", t.get("new_type", t["type"])))
            out.write(struct.pack("<Q", offsets[t["name"]]))
        out.write(b"\0" * (align(out.tell(), alignment) - out.tell()))
        data_base = out.tell()

        with open(a.input, "rb") as src:
            for t in keep:
                out.seek(data_base + offsets[t["name"]])
                if "new_span" in t:
                    out.write(b"\0" * t["new_span"])
                    out.write(b"\0" * (align(t["new_span"], alignment) - t["new_span"]))
                    continue
                src.seek(data_start + t["offset"])
                block = src.read(t["span"])
                out.write(block)
                out.write(b"\0" * (align(t["span"], alignment) - t["span"]))

    written = os.path.getsize(a.output)
    print(f"wrote {a.output}: {written/1e9:.2f} GB (-{(size - written)/1e9:.3f} GB)")


if __name__ == "__main__":
    sys.exit(main())
