"""The MCP server is an optional extra: the library must import and work without it."""

from __future__ import annotations

import subprocess
import sys
from pathlib import Path

PACKAGE_ROOT = Path(__file__).resolve().parents[1]

# A meta path hook that makes the extra's packages unimportable, as on an install without `hyperward[mcp]`.
BLOCK = """
import sys
class Block:
    def find_spec(self, name, path=None, target=None):
        if name.split(".")[0] in {"mcp", "mcp_types", "pydantic", "anyio"}:
            raise ModuleNotFoundError(f"No module named {name!r}", name=name)
sys.meta_path.insert(0, Block())
"""


def run(body: str) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        [sys.executable, "-c", BLOCK + body],
        cwd=PACKAGE_ROOT,
        capture_output=True,
        text=True,
        timeout=60,
        check=False,
    )


def test_the_library_imports_without_the_mcp_extra() -> None:
    done = run(
        "import hyperward, hyperward.broker, hyperward.policy, hyperward.guest\n"
        "print(sorted(m for m in sys.modules if m.split('.')[0] in {'mcp', 'pydantic', 'anyio'}))\n"
    )
    assert done.returncode == 0, done.stderr
    assert done.stdout.strip() == "[]"


def test_the_script_says_what_to_install_instead_of_a_traceback() -> None:
    done = run("from hyperward.mcp_launcher import main\nraise SystemExit(main([]))\n")
    assert done.returncode == 2, done.stderr
    assert 'pip install "hyperward[mcp]"' in done.stderr
    assert "Traceback" not in done.stderr
