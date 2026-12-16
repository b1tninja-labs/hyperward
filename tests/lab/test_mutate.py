"""scripts/mutate.py on a tiny scratch project: a covered line is killed, an uncovered one survives."""

from __future__ import annotations

import pathlib
import subprocess
import sys

ROOT = pathlib.Path(__file__).resolve().parents[2]
TOOL = ROOT / "scripts" / "mutate.py"

CHECK = "import sys, mod; sys.exit(0 if mod.f(2) == 4 else 1)"


def project(tmp: pathlib.Path) -> pathlib.Path:
    (tmp / "mod.py").write_text("def f(x):\n    y = 7  # unused\n    return x * 2\n", encoding="utf-8")
    (tmp / "check.py").write_text(CHECK, encoding="utf-8")
    return tmp


def mutate(root: pathlib.Path, old: str, new: str) -> tuple[int, str]:
    done = subprocess.run(
        [sys.executable, str(TOOL), "--root", str(root), "--copy", "mod.py", "check.py",
         "--cmd", f'"{sys.executable}" check.py', "--file", "mod.py", "--old", old, "--new", new],
        capture_output=True, text=True, check=False,
    )  # fmt: skip
    return done.returncode, done.stdout


def test_a_covered_mutation_is_killed(tmp_path: pathlib.Path) -> None:
    root = project(tmp_path)
    assert mutate(root, "x * 2", "x * 3")[0] == 0
    assert "KILLED" in mutate(root, "x * 2", "x * 3")[1]


def test_an_uncovered_mutation_survives(tmp_path: pathlib.Path) -> None:
    code, out = mutate(project(tmp_path), "y = 7", "y = 8")
    assert code == 1 and "SURVIVED" in out


def test_drifted_text_is_not_a_verdict_and_the_source_is_untouched(tmp_path: pathlib.Path) -> None:
    root = project(tmp_path)
    code, out = mutate(root, "x * 99", "x")
    assert code == 2 and "NOT-FOUND" in out
    assert (root / "mod.py").read_text(encoding="utf-8").count("x * 2") == 1
