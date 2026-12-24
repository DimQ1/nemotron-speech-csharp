"""Partner Center listing for VoiceType 2.3.0.0: the 2.0 texts with the new functions of 2.2 and 2.3 and new screenshots.

python docs/store/imports/make-listing-v2.3.0.py [--texts-only] <fresh Partner Center export> [<upload folder, default work/store-upload/v2.3.0>]
--texts-only: the screenshots and their captions stay as exported (one CSV, no pictures).

Texts: v2.3.0/texts.json (one block per language: short, meet, who, model, features, captions, notes); everything else comes from
make-listing-v2.0.0.py. Screenshots: v2.3.0/screenshots/<lang>/ (new behaviour, tools/store-screenshots) and the ones of
v2.0.0/screenshots/<lang>/ that are still true; a language without its own set gets the English one. The script writes the upload
folder (one CSV + screenshots/): Partner Center > Import listings > Import folder. Its name is the start of every screenshot path.
Afterwards the pictures of some languages are in another order: fix-screenshot-order.py writes the CSV that puts them right.
"""
import csv
import importlib.util
import json
import pathlib
import shutil
import sys

HERE = pathlib.Path(__file__).parent
ROOT = HERE.parents[2]
VERSION = "v2.3.0"
_spec = importlib.util.spec_from_file_location("listing_v2_0_0", HERE / "make-listing-v2.0.0.py")
base = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(base)
NEW = json.loads((HERE / VERSION / "texts.json").read_text(encoding="utf-8"))

# (folder, file, caption), at most 30: caption = a key of "captions" in texts.json, or the index of a 2.0 caption.
SCREENSHOTS = [
    ("v2.3.0", "01-meeting-offer.png", "offer"),
    ("v2.3.0", "06-meeting-recording.png", "recording"),
    ("v2.3.0", "02-live-speakers.png", "live"),
    ("v2.3.0", "03-history-speakers.png", "history"),
    ("v2.0.0", "02-live-translation.png", 1),
    ("v2.0.0", "03-ask-gemma.png", 2),
    ("v2.0.0", "04-translate-recording.png", 3),
    ("v2.3.0", "05-voices.png", "voices"),
    ("v2.3.0", "04-meetings-settings.png", "meetings"),
    ("v2.0.0", "05-typing-into-apps.png", 4),
    ("v2.0.0", "06-hotkeys.png", 5),
]


def shot(lang, folder, name):
    """The language's own picture, else the English one; None when there is none (then the picture is left out everywhere)."""
    for code in (base.SHOT_FOLDER[lang], "en"):
        path = HERE / folder / "screenshots" / code / name
        if path.exists():
            return path
    return None


def compose(lang):
    old, new = base.L[lang], NEW[lang]
    # intro, interface languages, dictation, history, AI, models, privacy, update from version 1, requirements
    p = old["description"].split("\n\n")
    assert len(p) == 9, (lang, len(p))
    history = p[3].split("\n")
    models = p[5].split("\n")
    p[3] = "\n".join(history[:2] + history[3:])  # "who spoke when" has a section of its own now
    p[5] = "\n".join([models[0], new["model"]] + models[2:])
    description = "\n\n".join(p[:3] + [new["meet"], new["who"]] + p[3:])
    features = old["features"][:1] + new["features"] + [f for i, f in enumerate(old["features"][1:], 1) if i != 5]
    return dict(old, short=new["short"], description=description, features=features, notes=new["notes"] + "\n\n" + p[7].replace("\n", ": "))


def main():
    args = [a for a in sys.argv[1:] if a != "--texts-only"]
    texts_only = "--texts-only" in sys.argv
    export = pathlib.Path(args[0])
    out = pathlib.Path(args[1]) if len(args) > 1 else ROOT / "work" / "store-upload" / VERSION
    shots = [s for s in SCREENSHOTS if shot("en-us", s[0], s[1])]
    for s in SCREENSHOTS:
        if s not in shots:
            print("left out, no English picture:", s[1])
    texts = {lang: compose(lang) for lang in base.LANGS}
    for lang, d in texts.items():
        assert set(NEW[lang]["captions"]) == {"offer", "recording", "live", "history", "meetings", "voices"}, lang
        d["captions"] = [NEW[lang]["captions"][c] if isinstance(c, str) else base.L[lang]["captions"][c] for _, _, c in shots]
        assert len(d["short"]) <= 1000 and len(d["description"]) <= 10000, lang
        assert len(d["notes"]) <= 1500, (lang, "notes", len(d["notes"]))
        assert len(d["features"]) <= base.MAX_FEATURES and all(len(t) <= 200 for t in d["features"] + d["captions"]), lang

    if out.exists():
        shutil.rmtree(out)
    values = {"Title": lambda l: "VoiceType", "ShortDescription": lambda l: texts[l]["short"],
              "Description": lambda l: texts[l]["description"], "ReleaseNotes": lambda l: texts[l]["notes"]}
    for i in range(30):
        values[f"DesktopScreenshot{i + 1}"] = lambda l, i=i: copy(l, i)
        values[f"DesktopScreenshotCaption{i + 1}"] = lambda l, i=i: texts[l]["captions"][i] if i < len(shots) else ""
    for i in range(base.MAX_FEATURES):
        values[f"Feature{i + 1}"] = lambda l, i=i: texts[l]["features"][i] if i < len(texts[l]["features"]) else ""
    for i in range(7):
        values[f"SearchTerm{i + 1}"] = lambda l, i=i: texts[l]["terms"][i]

    def copy(lang, i):
        if i >= len(shots):
            return ""
        folder, name, _ = shots[i]
        source = shot(lang, folder, name)
        target = out / "screenshots" / source.parent.name / f"{i + 1:02d}-{name.split('-', 1)[1]}"
        target.parent.mkdir(parents=True, exist_ok=True)
        if not target.exists():
            shutil.copyfile(source, target)
        return f"{out.name}/screenshots/{source.parent.name}/{target.name}"

    with open(export, encoding="utf-8-sig", newline="") as f:
        table = list(csv.reader(f))
    columns = table[0][4:]
    done = set()
    for row in table[1:]:
        if row and row[0] in values and not (texts_only and row[0].startswith("DesktopScreenshot")):
            done.add(row[0])
            row[4:] = [values[row[0]](c.lower() if c.lower() in base.LANGS else base._column_language(c)) for c in columns]
    missing = [k for k in ("Title", "ShortDescription", "Description", "ReleaseNotes", "Feature1") if k not in done]
    assert not missing, ("the export has no rows", missing)
    out.mkdir(parents=True, exist_ok=True)
    with open(out / f"listingData-store-import-{VERSION}.csv", "w", encoding="utf-8-sig", newline="") as f:
        csv.writer(f, lineterminator="\r\n").writerows(table)
    print(out, "texts only," if texts_only else f"{len(shots)} screenshots,", "languages:", " ".join(columns))


if __name__ == "__main__":
    main()
