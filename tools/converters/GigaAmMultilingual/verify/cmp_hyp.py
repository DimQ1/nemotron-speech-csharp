"""Compare a WerEval --hyp-out TSV with a torch_ref.py JSON: prints how many hypotheses are identical (after strip)."""
import sys, json, os
tsv, js = sys.argv[1], sys.argv[2]
ref = {r["name"]: r for r in json.load(open(js, encoding="utf-8"))}
head = sys.argv[3] if len(sys.argv) > 3 else "e2e"
same = n = 0
for line in open(tsv, encoding="utf-8"):
    path, _, hyp = line.rstrip("\n").partition("\t")
    name = os.path.basename(path)[:-4]
    if name not in ref:
        continue
    n += 1
    if hyp.strip() == ref[name][head].strip():
        same += 1
    else:
        print("DIFF", name, "\n  torch:", ref[name][head], "\n  C#   :", hyp)
print(f"identical {same}/{n}")
