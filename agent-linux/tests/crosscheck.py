"""Compares two frame dumps ("name hex" lines): the Python client's and the C# Frame.Encode's.

    python3 crosscheck.py python.txt csharp.txt

Frames must be byte-identical, except those listed in PARSED_ONLY: their JSON is compared after parsing, because
System.Text.Json escapes characters such as '"' as \\u0022 where Python writes \\" (both are valid JSON).
"""
from __future__ import annotations

import json
import struct
import sys

PARSED_ONLY = {"start_quoted"}


def load(path: str) -> dict[str, bytes]:
    out = {}
    for line in open(path, encoding="utf-8"):
        if line.strip():
            name, hexa = line.split()
            out[name] = bytes.fromhex(hexa)
    return out


def split(frame: bytes):
    (length,) = struct.unpack_from("<I", frame)
    assert len(frame) == 4 + length, "length field disagrees with the frame size"
    return frame[4], struct.unpack_from("<I", frame, 5)[0], frame[9:]


def main(py_path: str, cs_path: str) -> int:
    py, cs = load(py_path), load(cs_path)
    bad = 0
    if py.keys() != cs.keys():
        print("name mismatch:", sorted(py.keys() ^ cs.keys()))
        bad += 1
    for name in sorted(py.keys() & cs.keys()):
        if py[name] == cs[name]:
            print(f"IDENTICAL  {name} ({len(py[name])} bytes)")
        elif name in PARSED_ONLY:
            (pt, pc, pp), (ct, cc, cp) = split(py[name]), split(cs[name])
            same = (pt, pc) == (ct, cc) and json.loads(pp) == json.loads(cp)
            print(f"{'PARSED-EQ ' if same else 'DIFFERENT '} {name}: python {pp!r} / csharp {cp!r}")
            bad += not same
        else:
            print(f"DIFFERENT  {name}\n  python {py[name][:80].hex()}\n  csharp {cs[name][:80].hex()}")
            bad += 1
    print("OK" if not bad else f"{bad} problem(s)")
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1], sys.argv[2]))
