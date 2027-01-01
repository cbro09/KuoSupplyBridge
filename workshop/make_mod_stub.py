#!/usr/bin/env python3
"""Writes an empty Kenshi FCS data file (format 16, version 2, zero records) for Steam Workshop / mods.cfg."""
import struct
import sys
from pathlib import Path

AUTHOR = "CB"
DESCRIPTION = (
    "KuoSupplyBridge v0.5.0: Client + server bridge connecting KUO: Standalone, PZA's Supply Lines, "
    "The Wasteland Remembers, PZA's Service Record, Open Arms & Fiefdom. Adds Mark-for-Sale cage UI, "
    "dynamic slave labour pricing (incl. Open Arms caravan/bulk sales), and zero-free-money war contracts. GPL-3.0-or-later."
)


def put_str(buf: bytearray, text: str) -> None:
    raw = text.encode("utf-8")
    buf += struct.pack("<i", len(raw))
    buf += raw


def build_empty_mod() -> bytes:
    buf = bytearray()
    buf += struct.pack("<ii", 16, 2)
    put_str(buf, AUTHOR)
    put_str(buf, DESCRIPTION)
    put_str(buf, "")  # dependencies
    put_str(buf, "")  # referenced
    buf += struct.pack("<ii", 0, 0)
    return bytes(buf)


def main() -> None:
    out = Path(sys.argv[1] if len(sys.argv) > 1 else "KuoSupplyBridge.mod")
    out.parent.mkdir(parents=True, exist_ok=True)
    data = build_empty_mod()
    out.write_bytes(data)
    print(f"wrote {out} ({len(data)} bytes)")


if __name__ == "__main__":
    main()
