"""python -m alloy build <config.yaml> [--force]   (run from tools/converters/Alloy, with `python -I -m` only if the folder is on sys.path)."""
import argparse

from .pipeline import build


def main():
    ap = argparse.ArgumentParser(prog="alloy")
    sub = ap.add_subparsers(dest="cmd", required=True)
    b = sub.add_parser("build", help="build a hybrid model folder from a config")
    b.add_argument("config")
    b.add_argument("--force", action="store_true", help="refit even if fit.npz exists")
    a = ap.parse_args()
    if a.cmd == "build":
        build(a.config, force=a.force)


main()
