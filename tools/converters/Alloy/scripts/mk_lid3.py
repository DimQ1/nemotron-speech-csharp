"""ru|rest LDA (p2_langid.py --langs ru --rest en,de,...) -> the three-class file the alloy graph expects (en | ru | rest). The en class can never win,
so English goes with `rest` to the Parakeet branch (it punctuates; the raw GigaAM head does not).
usage: mk_lid3.py <ru_rest.npz from p2_langid.py> <out.npz> [old three-class langid.npz to compare the routing of dev/cal clips]"""
import os, sys
import numpy as np
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
from alloy import acts

z = np.load(sys.argv[1])
ru, rest = list(z["langs"]).index("ru"), list(z["langs"]).index("rest")
W = np.zeros((3, 1024), np.float32); b = np.zeros(3, np.float32)
W[1], b[1] = z["W"][ru], z["b"][ru]; W[2], b[2] = z["W"][rest], z["b"][rest]; b[0] = -1e4
np.savez(sys.argv[2], langs=np.array(["en", "ru", "rest"]), W=W, b=b)
for lang in ["ru", "uk", "bg", "en", "de"]:
    for which in ["dev", "cal"]:
        if not acts.exists(which, lang, "P19"):
            continue
        A = acts.Acts(which, lang, "P19")
        cls = [int(np.argmax((A.clip(i) @ W.T + b).mean(0))) for i in range(len(A))]
        print(which, lang, "clips", len(cls), "share en/ru/rest", [round(cls.count(k) / len(cls), 3) for k in range(3)])
