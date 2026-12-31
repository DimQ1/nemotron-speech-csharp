"""Partner Center listing for VoiceType 2.4.0.0: only "What's new" changes, everything else stays as it is in the export.

python docs/store/imports/make-listing-v2.4.0.py <fresh Partner Center export> [<upload folder, default work/store-upload/v2.4.0>]

"What's new" = the news of 2.4 (v2.4.0/texts.json), the first two points of 2.3 (meetings, voices: v2.3.0/texts.json) and the note for people who
come from version 1 (make-listing-v2.0.0.py). Import the one CSV file ("Import CSV"), then export again and compare: the import does not report gaps.
"""
import csv
import importlib.util
import json
import pathlib
import sys

HERE = pathlib.Path(__file__).parent
VERSION = "v2.4.0"
_spec = importlib.util.spec_from_file_location("listing_v2_3_0", HERE / "make-listing-v2.3.0.py")
before = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(before)
base = before.base
NEW = json.loads((HERE / VERSION / "texts.json").read_text(encoding="utf-8"))
MAX_NOTES = 1500


def notes(lang):
    old = before.compose(lang)["notes"].split("\n")
    end = old.index("")
    header, points, version1 = old[0], old[1:end], "\n".join(old[end + 1:])
    assert all(p.startswith("- ") for p in points[:2]) and version1, lang
    news = [NEW[lang]["header"]] + ["- " + p for p in NEW[lang]["news"]]
    text = "\n\n".join(["\n".join(news), "\n".join([header] + points[:2]), version1])
    assert len(text) <= MAX_NOTES, (lang, len(text))
    return text


def main():
    export = pathlib.Path(sys.argv[1])
    out = pathlib.Path(sys.argv[2]) if len(sys.argv) > 2 else HERE.parents[2] / "work" / "store-upload" / VERSION
    texts = {lang: notes(lang) for lang in base.LANGS}
    with open(export, encoding="utf-8-sig", newline="") as f:
        table = list(csv.reader(f))
    columns = table[0][4:]
    rows = [r for r in table[1:] if r and r[0] == "ReleaseNotes"]
    assert len(rows) == 1, "the export has no ReleaseNotes row"
    rows[0][4:] = [texts[c.lower() if c.lower() in base.LANGS else base._column_language(c)] for c in columns]
    out.mkdir(parents=True, exist_ok=True)
    with open(out / f"listingData-store-import-{VERSION}.csv", "w", encoding="utf-8-sig", newline="") as f:
        csv.writer(f, lineterminator="\r\n").writerows(table)
    print(out, "languages:", " ".join(columns))


if __name__ == "__main__":
    main()
