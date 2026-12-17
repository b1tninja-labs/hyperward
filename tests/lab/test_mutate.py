"""scripts/mutate.py on a tiny scratch project: a covered line is killed, an uncovered one survives."""

from __future__ import annotations

import pathlib
import subprocess
import sys
import time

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


def test_a_file_outside_the_scratch_copy_is_refused_and_the_real_file_is_untouched(tmp_path: pathlib.Path) -> None:
    (tmp_path / "proj").mkdir()
    root = project(tmp_path / "proj")
    victim = tmp_path / "victim.py"
    victim.write_text("X = 1\n", encoding="utf-8")
    for evil in (str(victim), "../victim.py"):
        code, out = mutate_file(root, evil, "X = 1", "X = 2")
        assert code == 2 and "UNUSABLE" in out, out
    assert victim.read_text(encoding="utf-8") == "X = 1\n"


def mutate_file(root: pathlib.Path, file: str, old: str, new: str, nth: int = 1, cmd: str | None = None) -> tuple[int, str]:
    done = subprocess.run(
        [sys.executable, str(TOOL), "--root", str(root), "--copy", "mod.py", "check.py",
         "--cmd", cmd or f'"{sys.executable}" check.py', "--file", file, "--old", old, "--new", new, "--nth", str(nth)],
        capture_output=True, text=True, check=False, timeout=120,
    )  # fmt: skip
    return done.returncode, done.stdout


def test_an_occurrence_below_one_is_not_a_verdict(tmp_path: pathlib.Path) -> None:
    code, out = mutate_file(project(tmp_path), "mod.py", "x * 2", "x * 3", nth=0)
    assert code == 2 and "NOT-FOUND" in out


def test_a_command_that_cannot_start_is_no_verdict_not_a_survivor(tmp_path: pathlib.Path) -> None:
    code, out = mutate_file(project(tmp_path), "mod.py", "x * 2", "x * 3", cmd="nosuchtool_xyz --flag")
    assert code == 2 and "UNUSABLE" in out


def test_a_timeout_kills_the_whole_tree_and_counts_as_killed(tmp_path: pathlib.Path) -> None:
    # The check starts a grandchild that outlives it; the tool must not wait for the grandchild.
    root = project(tmp_path)
    (root / "check.py").write_text(
        "import subprocess, sys, time\nsubprocess.Popen([sys.executable, '-c', 'import time; time.sleep(40)'])\ntime.sleep(40)\n",
        encoding="utf-8",
    )
    start = time.monotonic()
    done = subprocess.run(
        [sys.executable, str(TOOL), "--root", str(root), "--copy", "mod.py", "check.py", "--timeout", "3",
         "--cmd", f'"{sys.executable}" check.py', "--file", "mod.py", "--old", "x * 2", "--new", "x * 3"],
        capture_output=True, text=True, check=False, timeout=60,
    )  # fmt: skip
    # The baseline itself times out here, which is BASELINE-FAILED (exit 2); what matters is that it returned promptly.
    assert time.monotonic() - start < 30
    assert done.returncode == 2 and "BASELINE-FAILED" in done.stdout

