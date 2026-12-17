"""The test behind ROADMAP row src.recheck-learn: docs/sources.md records the raw re-read of the Hyper-V WMI v2 pages."""

from __future__ import annotations

import re
from pathlib import Path

SOURCES = Path(__file__).resolve().parents[2] / "docs" / "sources.md"
HEADING = "## Raw re-read of the Hyper-V WMI v2 pages"
ROW = re.compile(
    r"^\| `(?P<page>[a-z0-9-]+)` \| (?P<updated>\d{4}-\d{2}-\d{2}) \| (?P<bytes>\d+) \| `(?P<sha>[0-9a-f]{64})`"
)


def _section() -> list[str]:
    lines = SOURCES.read_text(encoding="utf-8").splitlines()
    start = next(i for i, line in enumerate(lines) if line.startswith(HEADING))
    end = next(
        (i for i in range(start + 1, len(lines)) if lines[i].startswith("## ")),
        len(lines),
    )
    return lines[start:end]


def test_the_reread_records_43_distinct_pages_each_with_a_sha256_and_a_size() -> None:
    rows = [m for m in map(ROW.match, _section()) if m]
    assert len(rows) == 43
    assert len({m["page"] for m in rows}) == 43
    assert all(int(m["bytes"]) > 0 for m in rows)
    assert (
        len({m["sha"] for m in rows}) >= 40
    )  # a few pages may share bytes; none should all be the same


def test_the_section_states_the_43_pages_and_the_date_of_the_fetch() -> None:
    text = "\n".join(_section())
    assert "43" in text and "2026-12-13" in text
