"""docs/quickstart.md, executed.

The quickstart is a guided path for a new user, and every command in it must work. This test reads the
file and runs what it says it runs:

  <!-- setup -->            a PowerShell block of `$env:NAME = "value"` lines: the environment every
                           runnable block gets (the test hooks and the fake backend). A variable the
                           test run already has (HYPERWARD_NATIVE_DLL) keeps the test run's value.
  <!-- runnable -->         a python block (run as `python -c` in a child process) or an sh block (each
                           `$ command` line is run without a shell, with `python` meaning this
                           interpreter). Each block starts from a fresh fake host.
  <!-- expect -->           the text block after it is compared, line for line, with what the block
                           printed.
  <!-- mcp-client-config -->  a json block in the shape an MCP client stores; the command and args in it
                           are started over stdio and must offer the tools the text says.
  <!-- broker-config -->   a json block for the broker, with <SID>, <ROOT> and <AUDIT> placeholders that
                           this test fills in.
  <!-- broker-command -->  the sh block that starts the broker; it is run with the fake backend, against
                           the config above it, and the python blocks marked `broker` talk to it.
  <!-- audit-sample -->    a text block of audit lines; the keys must be keys the real audit file has.
  <!-- real-host -->       needs a real Hyper-V host. Never run, and the document says so.

Any python, sh, powershell or json block without one of these markers fails this test, so a command
cannot slip into the document unchecked. Set QS_PRINT to a file name to append each block's real output
there, as JSON lines, instead of comparing it (for writing a new expect block).
"""

from __future__ import annotations

import asyncio
import dataclasses
import importlib.util
import json
import os
import pathlib
import re
import shlex
import subprocess
import sys
import time
import uuid

import pytest
from test_power import child, hook_env

pytestmark = [
    pytest.mark.skipif(
        not os.environ.get("HYPERWARD_NATIVE_DLL"),
        reason="set HYPERWARD_NATIVE_DLL to the built DLL",
    ),
    pytest.mark.skipif(
        importlib.util.find_spec("mcp") is None,
        reason="needs the mcp package (pip install mcp)",
    ),
]

_ROOT = pathlib.Path(__file__).resolve().parents[2]
_PACKAGE_DIR = pathlib.Path(__file__).resolve().parents[1]
DOC = _ROOT / "docs" / "quickstart.md"
BROKER = pathlib.Path(
    os.environ.get("HYPERWARD_BROKER_EXE")
    or _ROOT
    / "src"
    / "HyperWard.Broker"
    / "bin"
    / "Debug"
    / "net10.0-windows"
    / "hyperward-broker.exe"
)
PIPE_IN_DOC = "hyperward-quickstart"
MARKERS = (
    "setup",
    "runnable",
    "expect",
    "mcp-client-config",
    "broker-config",
    "broker-command",
    "audit-sample",
    "real-host",
)
CHECKED_LANGUAGES = ("python", "sh", "powershell", "json")
MARKER = re.compile(r"^<!--\s*(" + "|".join(MARKERS) + r")((?:\s+[a-z-]+)*)\s*-->$")


@dataclasses.dataclass
class Block:
    marker: str
    flags: frozenset[str]
    lang: str
    body: str
    section: str
    line: int
    expect: str | None = None


def parse(text: str) -> tuple[list[Block], list[str]]:
    """The tagged blocks of the document in order, and the problems found (untagged or misplaced)."""
    blocks: list[Block] = []
    problems: list[str] = []
    section = ""
    pending: tuple[str, frozenset[str], int] | None = None
    lines = text.splitlines()
    i = 0
    while i < len(lines):
        line = lines[i]
        i += 1
        if line.startswith("## "):  # the track; a ### heading is a step inside it
            section = line[3:].strip()
        if (m := MARKER.match(line.strip())) is not None:
            if pending is not None:
                problems.append(
                    f"line {pending[2]}: marker '{pending[0]}' is not followed by a code block"
                )
            pending = (m.group(1), frozenset(m.group(2).split()), i)
            continue
        if line.startswith("```"):
            lang = line[3:].strip()
            start = i
            body: list[str] = []
            while i < len(lines) and not lines[i].startswith("```"):
                body.append(lines[i])
                i += 1
            i += 1  # the closing fence
            code = "\n".join(body)
            if pending is not None:
                marker, flags, _ = pending
                pending = None
                if marker == "expect":
                    previous = blocks[-1] if blocks else None
                    if (
                        previous is None
                        or previous.marker != "runnable"
                        or previous.expect is not None
                    ):
                        problems.append(
                            f"line {start}: <!-- expect --> must follow a runnable block"
                        )
                    else:
                        previous.expect = code
                    continue
                blocks.append(Block(marker, flags, lang, code, section, start))
            elif lang in CHECKED_LANGUAGES:
                problems.append(
                    f"line {start}: a {lang} block with no marker (see the module docstring)"
                )
            continue
        if pending is not None and line.strip():
            problems.append(
                f"line {pending[2]}: marker '{pending[0]}' is followed by text, not a code block"
            )
            pending = None
    if pending is not None:
        problems.append(f"line {pending[2]}: marker '{pending[0]}' ends the file")
    return blocks, problems


def document() -> tuple[list[Block], list[str]]:
    return parse(DOC.read_text(encoding="utf-8"))


def setup_vars(blocks: list[Block]) -> dict[str, str]:
    found: dict[str, str] = {}
    for b in blocks:
        if b.marker == "setup":
            for m in re.finditer(r'^\$env:(\w+)\s*=\s*"([^"]*)"', b.body, re.MULTILINE):
                found[m.group(1)] = m.group(2)
    # The DLL path is the test run's own, because it is a build output, not a fixed place.
    found.pop("HYPERWARD_NATIVE_DLL", None)
    return found


def lines_of(text: str) -> list[str]:
    return [line.rstrip() for line in text.replace("\r", "").strip().splitlines()]


def check(block: Block, actual: list[str]) -> None:
    if (target := os.environ.get("QS_PRINT")) is not None:
        with open(target, "a", encoding="utf-8") as out:
            out.write(json.dumps({"line": block.line, "output": actual}) + "\n")
        return
    assert block.expect is not None, (
        f"line {block.line}: no <!-- expect --> block follows, but it printed {actual}"
    )
    assert actual == lines_of(block.expect), f"line {block.line} ({block.section})"


def run_python(block: Block, env: dict[str, str]) -> list[str]:
    return child(block.body, **env)


def run_shell(block: Block, env: dict[str, str]) -> list[str]:
    environ = {
        k: v
        for k, v in os.environ.items()
        if not k.startswith("HYPERWARD_")
        or k in ("HYPERWARD_NATIVE_DLL", "HYPERWARD_AGENT_EXE")
    }
    environ.update(hook_env(env))
    environ["COLUMNS"] = "80"
    out: list[str] = []
    for raw in block.body.splitlines():
        if not raw.startswith("$ "):
            continue
        words = shlex.split(raw[2:])
        local = dict(environ)
        while words and re.match(r"^[A-Z_]+=", words[0]):
            name, _, value = words.pop(0).partition("=")
            local[name] = value
        if words[0] == "python":
            words[0] = sys.executable
        result = subprocess.run(
            words,
            env=local,
            cwd=_PACKAGE_DIR,
            capture_output=True,
            text=True,
            check=False,
        )
        assert result.returncode == 0, f"line {block.line}: {raw}: {result.stderr}"
        out.extend(result.stdout.replace("\r", "").strip().splitlines())
    return out


def run_runnable(block: Block, env: dict[str, str]) -> None:
    if block.lang == "python":
        actual = run_python(block, env)
    else:
        assert block.lang == "sh", (
            f"line {block.line}: a runnable block is python or sh"
        )
        actual = run_shell(block, env)
    check(block, actual)


def test_every_code_block_is_tagged_and_every_marker_has_a_block() -> None:
    blocks, problems = document()
    assert not problems, problems
    kinds = {b.marker for b in blocks}
    assert {
        "setup",
        "runnable",
        "mcp-client-config",
        "broker-config",
        "broker-command",
        "real-host",
    } <= kinds
    for b in blocks:
        if b.marker == "runnable":
            assert b.lang in ("python", "sh"), b.line
        if b.marker == "real-host":
            assert b.lang in ("python", "sh", "powershell", "json"), b.line


def test_the_document_is_honest_about_the_real_host() -> None:
    text = DOC.read_text(encoding="utf-8")
    blocks, _ = document()
    assert any(b.marker == "real-host" for b in blocks)
    assert "has not run" in text or "have not run" in text or "never run" in text
    assert (
        "NOT_IMPLEMENTED" in text
    )  # what the real backend refuses is named, not left to be found out


def sections(prefix: str) -> list[Block]:
    blocks, _ = document()
    return [b for b in blocks if b.section.startswith(prefix)]


def test_track_1_the_python_library_against_the_fake_backend() -> None:
    blocks, _ = document()
    env = setup_vars(blocks)
    ran = 0
    for b in sections("Track 1"):
        if b.marker == "runnable":
            run_runnable(b, env)
            ran += 1
    assert ran >= 6


def test_track_2_the_mcp_server_with_a_policy() -> None:
    from mcp.client import Client
    from mcp.client.stdio import StdioServerParameters

    blocks, _ = document()
    env = setup_vars(blocks)
    ran = 0
    for b in sections("Track 2"):
        if b.marker == "runnable":
            run_runnable(b, env)
            ran += 1
        elif b.marker == "mcp-client-config":
            config = json.loads(b.body)["mcpServers"]["hyperward"]
            args = config["args"]
            server_env = {
                k: v
                for k, v in os.environ.items()
                if not k.startswith("HYPERWARD_") or k in ("HYPERWARD_NATIVE_DLL",)
            }
            server_env.update(hook_env(env))
            server_env.update(config.get("env", {}))
            assert "HYPERWARD_BACKEND" not in config.get("env", {}), (
                "a client config must not carry a test hook"
            )

            async def tools() -> list[str]:
                params = StdioServerParameters(
                    command=sys.executable,
                    args=args,
                    env=server_env,
                    cwd=str(_PACKAGE_DIR),
                )
                async with Client(params) as c:
                    return sorted(t.name for t in (await c.list_tools()).tools)

            offered = asyncio.run(tools())
            assert (
                "list_vms" in offered
                and "vm_power" in offered
                and "delete_vm" not in offered
            )
            ran += 1
    assert ran >= 4


# ---- track 3: the broker --------------------------------------------------------------------------


def _my_sid() -> str:
    out = subprocess.run(
        ["whoami", "/user", "/fo", "csv", "/nh"],
        capture_output=True,
        text=True,
        check=True,
    ).stdout
    match = re.search(r"S-1-[\d-]+", out)
    assert match, out
    return match.group(0)


def _json_text(value: str) -> str:
    return json.dumps(value)[1:-1]


class RunningBroker:
    def __init__(
        self, tmp: pathlib.Path, config_text: str, command: str, pipe: str
    ) -> None:
        self.dir = tmp / ("broker-" + uuid.uuid4().hex[:8])
        self.dir.mkdir()
        subprocess.run(
            [
                "icacls",
                str(self.dir),
                "/inheritance:r",
                "/grant:r",
                f"*{_my_sid()}:(OI)(CI)F",
            ],
            capture_output=True,
            check=True,
        )
        self.root = self.dir / "disks"
        self.root.mkdir()
        self.audit = self.dir / "audit.jsonl"
        text = (
            config_text.replace("<SID>", _my_sid())
            .replace("<ROOT>", _json_text(str(self.root)))
            .replace("<AUDIT>", _json_text(str(self.audit)))
        )
        json.loads(
            text
        )  # the document's config is valid JSON once the placeholders are filled in
        self.config = self.dir / "broker.json"
        self.config.write_text(text, encoding="utf-8")
        words = shlex.split(command.replace("\\\n", " "))
        assert words[0] == "hyperward-broker", words
        words[0] = str(BROKER)
        assert "--config" in words
        words[words.index("--config") + 1] = str(self.config)
        self.pipe = pipe
        words = [pipe if w == PIPE_IN_DOC else w for w in words]
        self.process = subprocess.Popen(
            words, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, text=True
        )
        deadline = time.monotonic() + 20
        while True:
            try:
                with open(rf"\\.\pipe\{pipe}", "r+b", buffering=0):
                    break
            except OSError:
                if time.monotonic() > deadline or self.process.poll() is not None:
                    raise AssertionError(
                        f"the broker did not start: {self.process.stderr.read() if self.process.poll() is not None else ''}"
                    ) from None
                time.sleep(0.1)

    def stop(self) -> None:
        self.process.kill()
        self.process.wait()
        if self.process.stderr:
            self.process.stderr.close()


def test_track_3_the_broker_with_a_config(tmp_path: pathlib.Path) -> None:
    if not BROKER.exists():
        pytest.skip(f"broker not built: {BROKER}")
    blocks, _ = document()
    env = setup_vars(blocks)
    track = sections("Track 3")
    running: RunningBroker | None = None
    pipe = "hw-qs-" + uuid.uuid4().hex[:12]
    config_text: str | None = None
    ran = 0
    audit_seen: list[dict[str, object]] = []
    try:
        for b in track:
            if b.marker == "broker-config":
                if running is not None:
                    running.stop()
                    running = None
                config_text = b.body
            elif b.marker == "broker-command":
                assert config_text is not None, (
                    "a broker-command block needs the broker-config block before it"
                )
                running = RunningBroker(tmp_path, config_text, b.body, pipe)
            elif b.marker == "runnable":
                assert running is not None, (
                    f"line {b.line}: a broker block needs a running broker"
                )
                assert "broker" in b.flags or b.lang == "python"
                run_runnable(b, {**env, "HYPERWARD_BROKER_PIPE": pipe})
                ran += 1
            elif b.marker == "audit-sample":
                assert running is not None
                audit_seen = [
                    json.loads(x)
                    for x in running.audit.read_text(encoding="utf-8").splitlines()
                    if x.strip()
                ]
                sample = [json.loads(x) for x in b.body.strip().splitlines()]
                real_keys = {
                    p: {k for rec in audit_seen if rec.get("phase") == p for k in rec}
                    for p in ("started", "outcome")
                }
                for rec in sample:
                    assert set(rec) <= real_keys[rec["phase"]], (
                        rec,
                        real_keys[rec["phase"]],
                    )
                assert any(rec.get("phase") == "started" for rec in audit_seen)
    finally:
        if running is not None:
            running.stop()
    assert ran >= 2
    assert audit_seen, (
        "the audit-sample block must come after the blocks that make the broker write"
    )
