"""Driver for host.ps1: one long-lived Windows PowerShell child, JSON lines both ways.

Spike code, standard library only. Run a guest check with:

    python psdirect.py --vm NAME --credential-file C:\\path\\guest.cred.xml
"""

from __future__ import annotations

import argparse
import json
import pathlib
import subprocess
import sys
from dataclasses import dataclass
from typing import Any

_HOST = pathlib.Path(__file__).with_name("host.ps1")
_PREFIX = "@@HW "


@dataclass(frozen=True)
class ExecResult:
    stdout: str
    stderr: str
    exit_code: int
    timed_out: bool
    guest_ms: int
    ms: int


class HostError(Exception):
    pass


class PsDirectHost:
    def __init__(self) -> None:
        self._proc = subprocess.Popen(
            ["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", str(_HOST)],
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            encoding="utf-8",
            bufsize=1,
        )
        self._next = 0

    def request(self, op: str, **fields: Any) -> dict[str, Any]:
        assert self._proc.stdin and self._proc.stdout
        self._next += 1
        self._proc.stdin.write(json.dumps({"id": self._next, "op": op, **fields}) + "\n")
        self._proc.stdin.flush()
        while True:
            line = self._proc.stdout.readline()
            if not line:
                err = self._proc.stderr.read() if self._proc.stderr else ""
                raise HostError(f"host exited: {err.strip()}")
            if line.startswith(_PREFIX):
                reply = json.loads(line[len(_PREFIX) :])
                break
        if reply.get("id") != self._next:
            raise HostError(f"reply id {reply.get('id')} != {self._next}")
        if not reply.get("ok"):
            raise HostError(reply.get("error", "unknown error"))
        return reply

    def open_local(self) -> str:
        return self.request("open", target="local")["session"]

    def open_vm(self, vm: str, credential_file: str) -> tuple[str, int]:
        reply = self.request("open", vm=vm, credential_file=credential_file)
        return reply["session"], reply["ms"]

    def exec(self, session: str, argv: list[str], stdin: str = "", timeout_ms: int = 30000) -> ExecResult:
        # list2cmdline applies the MS C runtime quoting rules that the guest process will parse.
        reply = self.request(
            "exec",
            session=session,
            file=argv[0],
            args=subprocess.list2cmdline(argv[1:]),
            stdin=stdin,
            timeout_ms=timeout_ms,
        )
        return ExecResult(
            reply["stdout"], reply["stderr"], reply["exit_code"], reply["timed_out"], reply["guest_ms"], reply["ms"]
        )

    def close(self, session: str) -> None:
        self.request("close", session=session)

    def shutdown(self) -> None:
        if self._proc.stdin:
            self._proc.stdin.close()
        self._proc.wait(timeout=30)

    def __enter__(self) -> PsDirectHost:
        return self

    def __exit__(self, *exc: object) -> None:
        self.shutdown()


def _guest_check(vm: str, credential_file: str) -> int:
    """The spike 2 checks against a real Windows guest. Read-only apart from processes it starts."""
    with PsDirectHost() as host:
        session, open_ms = host.open_vm(vm, credential_file)
        print(f"open: {open_ms} ms")
        checks: list[tuple[str, list[str], str]] = [
            ("streams", ["cmd.exe", "/c", "echo out & echo err 1>&2 & exit /b 3"], ""),
            ("stdin", ["findstr.exe", "x"], "axb\nnope\nxx\n"),
            ("unicode", ["powershell.exe", "-NoProfile", "-Command", "[Console]::OutputEncoding=[Text.Encoding]::UTF8; 'h\u00e9llo \u2713'"], ""),
            ("pwsh-error", ["powershell.exe", "-NoProfile", "-Command", "Write-Error boom; exit 7"], ""),
            # Interactive console programs: choice reads the console, not redirected stdin.
            ("interactive", ["choice.exe", "/c", "yn", "/t", "3", "/d", "n"], "y"),
        ]
        for name, argv, stdin in checks:
            r = host.exec(session, argv, stdin=stdin, timeout_ms=15000)
            print(f"{name}: exit={r.exit_code} timed_out={r.timed_out} ms={r.ms} guest_ms={r.guest_ms}")
            print(f"  stdout={r.stdout!r}")
            print(f"  stderr={r.stderr!r}")
        for i in range(3):
            r = host.exec(session, ["cmd.exe", "/c", "ver"])
            print(f"reuse {i}: {r.ms} ms")
        host.close(session)
    return 0


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--vm", required=True)
    parser.add_argument("--credential-file", required=True)
    ns = parser.parse_args()
    sys.exit(_guest_check(ns.vm, ns.credential_file))
