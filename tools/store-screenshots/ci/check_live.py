"""Compares the live transcript of picture 02 (<lang>-live.txt, the names of the window's accessibility tree) with the weekly
script, reply by reply: the speaker, the order, and no sentence split or lost.

    python check_live.py <meetings.json> <lang-live.txt> [<lang-live.txt> ...]
"""
import difflib
import json
import pathlib
import re
import sys


def words(text):
    return re.findall(r"[a-z0-9']+", text.lower())


def live_replies(path):
    replies = []
    for line in pathlib.Path(path).read_text(encoding="utf-8-sig").splitlines():
        if line.endswith("[ComboBox]"):  # the translation card starts here
            break
        match = re.match(r"^(.*?) \W*\d+:\d\d\W*?: (.*) \[Group\]$", line)
        if match:
            name = match[1].strip(" ·\u200e\u200f\u202a\u202b\u202c\u2066\u2067\u2068\u2069")
            replies.append((name, match[2]))
    return replies


def main():
    script = json.loads(pathlib.Path(sys.argv[1]).read_text(encoding="utf-8"))["recordings"]["weekly"]["turns"]
    failed = False
    for path in sys.argv[2:]:
        live = live_replies(path)
        problems = [] if len(live) == len(script) else [f"{len(live)} replies, the script has {len(script)}"]
        for i, ((who, text), (name, heard)) in enumerate(zip(script, live), 1):
            ratio = difflib.SequenceMatcher(None, words(text), words(heard)).ratio()
            if name != who or ratio < 0.85:
                problems.append(f"reply {i}: {who} expected, '{name}' shown, words match {ratio:.2f}: {heard}")
        failed |= bool(problems)
        print(f"{path}: {'OK' if not problems else 'WRONG'}")
        for p in problems:
            print("   " + p)
    sys.exit(1 if failed else 0)


main()
