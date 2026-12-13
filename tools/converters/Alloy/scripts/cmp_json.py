"""WER of result json files (list of {n,ref,raw,e2e}) on the first N clips. usage: cmp_json.py N field file..."""
import sys, os, json
sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
from alloy.common import wer
n, field = int(sys.argv[1]), sys.argv[2]
for f in sys.argv[3:]:
    rows = json.load(open(f, encoding="utf-8"))[:n]
    print(os.path.basename(f), len(rows), wer([r["ref"] for r in rows], [r[field] for r in rows]))
