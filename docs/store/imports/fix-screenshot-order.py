"""Second pass of a listing import with pictures: Partner Center stores the pictures of a language in the order in which their uploads ended.

python docs/store/imports/fix-screenshot-order.py <CSV that was imported with the folder> <export made after that import> <CSV to write>

The export names every picture by its address. This writes the same export with the pictures and their captions in the order of the first
CSV (a picture is known by its caption); imported as a single CSV it uploads nothing and only changes the order.
"""
import csv
import sys


def load(path):
    with open(path, encoding="utf-8-sig", newline="") as f:
        return list(csv.reader(f))


def rows(table):
    return {r[0]: r for r in table[1:] if r}


def main():
    wanted, exported, out = sys.argv[1:4]
    want, table = rows(load(wanted)), load(exported)
    have = rows(table)
    changed = []
    for i in range(4, len(table[0])):
        shots = [(have[f"DesktopScreenshot{n}"][i], have[f"DesktopScreenshotCaption{n}"][i]) for n in range(1, 31)]
        shots = [s for s in shots if s[0]]
        captions = [c for n in range(1, 31) if (c := want[f"DesktopScreenshotCaption{n}"][i])]
        assert sorted(c for _, c in shots) == sorted(captions) and len(set(captions)) == len(captions), (table[0][i], len(shots), len(captions))
        ordered = sorted(shots, key=lambda s: captions.index(s[1]))
        if ordered != shots:
            changed.append(table[0][i])
        for n in range(1, 31):
            url, caption = ordered[n - 1] if n <= len(ordered) else ("", "")
            have[f"DesktopScreenshot{n}"][i], have[f"DesktopScreenshotCaption{n}"][i] = url, caption
    with open(out, "w", encoding="utf-8-sig", newline="") as f:
        csv.writer(f, lineterminator="\r\n").writerows(table)
    print("put in order:", len(changed), *changed)


if __name__ == "__main__":
    main()
