"""Repeatable mutation check: apply one exact-text mutation to a scratch copy and run a test command there.

This is the reproducer for the sweeps in docs/mutation-sweep.md. The tables there record (file, line, replaced text);
this tool turns one such row into a verdict. Standard library only. The repository tree is never written: the paths
named by --copy are copied into a temp directory (outside the repository), the text is replaced there, the command
runs there, and the directory is removed.

    python scripts/mutate.py --file scripts/lab/rdp_probe.py --old "MAX_CAP = 65536" --new "MAX_CAP = 1"
    python scripts/mutate.py --spec mutants.json          # [{"id": "X1", "file": ..., "old": ..., "new": ..., "nth": 1}]

Default scope is the lab tools (--copy scripts/lab tests/lab/test_lab_rdp_probe.py, command `python -m pytest tests/lab/test_lab_rdp_probe.py -q -x -p no:cacheprovider`).
For the .NET sweeps pass --copy for the whole tree and --cmd "dotnet test tests/HyperWard.Core.Tests"; they are slow.

Verdicts: KILLED (the command failed or timed out), SURVIVED (it passed), BASELINE-FAILED (it failed unmutated, so no
verdict is possible), NOT-FOUND (the text does not occur that often; the row has drifted). Exit 0 when nothing survived
and nothing is unusable, 1 when a mutant survived, 2 when a verdict was impossible.
"""

from __future__ import annotations

import argparse
import json
import os
import pathlib
import shlex
import shutil
import subprocess
import sys
import tempfile

ROOT = pathlib.Path(__file__).resolve().parents[1]
DEFAULT_COPY = ["scripts/lab", "tests/lab/test_lab_rdp_probe.py"]
DEFAULT_CMD = "python -m pytest tests/lab/test_lab_rdp_probe.py -q -x -p no:cacheprovider"


class Unusable(Exception):
    """The request cannot give a verdict (a bad path, a missing tool, a malformed spec): exit 2, never a verdict."""


def _inside(base: pathlib.Path, rel: str) -> pathlib.Path:
    """base/rel, refusing an absolute path or a `..` that would leave base (the repository must never be written)."""
    out = (base / rel).resolve()
    if pathlib.PurePath(rel).is_absolute() or not out.is_relative_to(base.resolve()):
        raise Unusable(f"path {rel!r} is not inside {base}")
    return out


def _ignore(_dir: str, names: list[str]) -> set[str]:
    return {n for n in names if n in {"__pycache__", ".pytest_cache", "bin", "obj", ".git"}}


def stage(root: pathlib.Path, copy: list[str], dest: pathlib.Path) -> None:
    (dest / ".git").mkdir()  # an empty marker: the lab tools look for a repository root, as they do in the real tree
    for rel in copy:
        src = _inside(root, rel)
        out = _inside(dest, rel)
        if not src.exists():
            raise Unusable(f"--copy path {rel!r} does not exist under {root}")
        out.parent.mkdir(parents=True, exist_ok=True)
        if src.is_dir():
            shutil.copytree(src, out, ignore=_ignore)
        else:
            shutil.copy2(src, out)


def apply(path: pathlib.Path, old: str, new: str, nth: int) -> bool:
    """Replace the nth (1-based) occurrence of old; False when there are fewer than nth."""
    if nth < 1:
        return False
    text = path.read_text(encoding="utf-8", newline="")
    pos = -1
    for _ in range(nth):
        pos = text.find(old, pos + 1)
        if pos < 0:
            return False
    path.write_text(text[:pos] + new + text[pos + len(old) :], encoding="utf-8", newline="")
    return True


def run(cmd: str, cwd: pathlib.Path, timeout: float) -> bool:
    """True when the command passes. A timeout counts as failure (a hang is a kill, as in the sweeps)."""
    try:
        argv = [w.strip('"') for w in shlex.split(cmd, posix=os.name != "nt")]  # keep backslashes on Windows
    except ValueError as exc:
        raise Unusable(f"cannot read --cmd: {exc}") from exc
    if not argv:
        raise Unusable("--cmd is empty")
    # No pipes: a surviving grandchild (dotnet's testhost) cannot hold one open and hang the wait after the kill.
    try:
        proc = subprocess.Popen(argv, cwd=cwd, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                start_new_session=os.name != "nt")
    except OSError as exc:
        raise Unusable(f"cannot start {argv[0]!r}: {exc}") from exc
    try:
        return proc.wait(timeout=timeout) == 0
    except subprocess.TimeoutExpired:
        _kill_tree(proc)
        return False


def _kill_tree(proc: subprocess.Popen[bytes]) -> None:
    """Kill the command and everything it started, so a hung test host cannot outlive the run or lock the scratch dir."""
    if os.name == "nt":
        subprocess.run(["taskkill", "/F", "/T", "/PID", str(proc.pid)], capture_output=True, check=False)
    else:
        import signal

        try:
            os.killpg(proc.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
    proc.wait()


def check(spec: dict[str, object], root: pathlib.Path, copy: list[str], cmd: str, timeout: float) -> str:
    """Verdict for one mutation, in a fresh scratch copy that is removed afterwards."""
    with tempfile.TemporaryDirectory(prefix="hw-mutate-") as tmp:
        scratch = pathlib.Path(tmp)
        stage(root, copy, scratch)
        for key in ("file", "old", "new"):
            if key not in spec:
                raise Unusable(f"a spec entry has no {key!r}")
        target = _inside(scratch, str(spec["file"]))
        if not target.is_file() or not apply(target, str(spec["old"]), str(spec["new"]), int(spec.get("nth", 1))):  # type: ignore[call-overload]
            return "NOT-FOUND"
        return "SURVIVED" if run(cmd, scratch, timeout) else "KILLED"


def baseline_ok(root: pathlib.Path, copy: list[str], cmd: str, timeout: float) -> bool:
    with tempfile.TemporaryDirectory(prefix="hw-mutate-") as tmp:
        stage(root, copy, pathlib.Path(tmp))
        return run(cmd, pathlib.Path(tmp), timeout)


def main(argv: list[str] | None = None) -> int:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--root", type=pathlib.Path, default=ROOT, help="tree to copy from (default: this repository)")
    p.add_argument("--copy", nargs="+", default=DEFAULT_COPY, help="paths under --root to copy into the scratch dir")
    p.add_argument("--cmd", default=DEFAULT_CMD, help="test command, run in the scratch dir")
    p.add_argument("--timeout", type=float, default=300.0, help="seconds before a run counts as killed")
    p.add_argument("--spec", type=pathlib.Path, help="JSON list of {id, file, old, new, nth?}")
    p.add_argument("--file")
    p.add_argument("--old")
    p.add_argument("--new")
    p.add_argument("--nth", type=int, default=1)
    a = p.parse_args(argv)
    if a.spec:
        specs = json.loads(a.spec.read_text(encoding="utf-8"))
    elif a.file and a.old is not None and a.new is not None:
        specs = [{"id": "M1", "file": a.file, "old": a.old, "new": a.new, "nth": a.nth}]
    else:
        p.error("give --spec, or --file with --old and --new")
    try:
        if not baseline_ok(a.root, a.copy, a.cmd, a.timeout):
            print("BASELINE-FAILED: the command fails without any mutation")
            return 2
        verdicts = []
        for s in specs:
            v = check(s, a.root, a.copy, a.cmd, a.timeout)
            verdicts.append(v)
            print(f"{s.get('id', '?')}\t{v}\t{s['file']}")
    except Unusable as exc:
        print(f"UNUSABLE: {exc}")
        return 2
    if "NOT-FOUND" in verdicts:
        return 2
    return 1 if "SURVIVED" in verdicts else 0


if __name__ == "__main__":
    sys.exit(main())
