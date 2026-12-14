"""show_diff.py <split> <tsv> <lang> [max]: the clips of a language with errors, reference vs hypothesis."""
import os, sys
sys.path.insert(0, os.path.dirname(__file__))
from wercommon import tokenize, levenshtein
split, tsv, lang = sys.argv[1:4]
mx = int(sys.argv[4]) if len(sys.argv) > 4 else 40
shown = 0
for line in open(tsv, encoding="utf-8"):
    path, _, hyp = line.rstrip("\n").partition("\t")
    if not path.startswith(lang + "/"):
        continue
    ref = open(os.path.join(os.environ.get("GIGAAM_DATA", "data"), split, path[:-4] + ".txt"), encoding="utf-8").read().strip()
    e = levenshtein(tokenize(ref), tokenize(hyp))
    if e:
        shown += 1
        print(f"{path} err={e}\n  REF {ref}\n  HYP {hyp}")
        if shown >= mx:
            break
