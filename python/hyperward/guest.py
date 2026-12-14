"""Run processes inside a guest through hyperward-agent, over a Hyper-V socket.

No guest credentials are involved: the agent's socket is reachable only from the host, and on the
host only by callers with Hyper-V rights. Everything a guest process prints is untrusted data.

    with hyperward.guest.connect("hw-guest") as guest:
        result = guest.run(["cmd.exe", "/c", "ver"])
        shell = guest.start(["powershell.exe"], pty=(120, 30))
"""

from __future__ import annotations

import base64
import time
import uuid
from dataclasses import dataclass
from typing import Literal

from ._native import NativeLibrary, load
from .errors import ErrorCode, HyperWardError
from .power import resolve

EventKind = Literal["stdout", "stderr", "exit", "error"]


@dataclass(frozen=True, slots=True)
class GuestEvent:
    """One event from a guest process. The stream ends with exactly one "exit" or "error"."""

    kind: EventKind
    data: bytes = b""
    exit_code: int | None = None
    message: str | None = None


@dataclass(frozen=True, slots=True)
class RunResult:
    stdout: bytes
    stderr: bytes
    exit_code: int


@dataclass(frozen=True, slots=True)
class AgentInfo:
    agent: str
    version: int
    os: str


class GuestProcess:
    """A process in the guest. Not thread-safe; use one reader."""

    def __init__(self, guest: Guest, channel: int) -> None:
        self._guest = guest
        self._channel = channel
        self.finished = False

    def read(self, timeout: float | None = None) -> GuestEvent | None:
        """The next event, or None if none arrives within timeout seconds (None waits forever)."""
        if self.finished:
            return None
        lib, session = self._guest._live()
        # Wait in slices so Ctrl+C is noticed between them.
        deadline = None if timeout is None else time.monotonic() + timeout
        while True:
            remaining = (
                1.0
                if deadline is None
                else max(0.0, min(1.0, deadline - time.monotonic()))
            )
            raw = lib.guest_read(session, self._channel, int(remaining * 1000))
            if raw is not None:
                event = GuestEvent(
                    kind=raw["kind"],
                    data=base64.b64decode(raw["data"]) if raw.get("data") else b"",
                    exit_code=raw.get("exit_code"),
                    message=raw.get("message"),
                )
                self.finished = event.kind in ("exit", "error")
                return event
            if deadline is not None and time.monotonic() >= deadline:
                return None

    def write(self, data: bytes) -> None:
        if data:
            lib, session = self._guest._live()
            lib.guest_write(session, self._channel, data)

    def close_stdin(self) -> None:
        """End of input (pipe mode). Ignored under a pty, where programs read keystrokes instead."""
        lib, session = self._guest._live()
        lib.guest_write(session, self._channel, b"")

    def resize(self, cols: int, rows: int) -> None:
        """Sets the terminal size (columns, rows) of a process started with a pty. The agent refuses it for a pipe process."""
        lib, session = self._guest._live()
        lib.guest_resize(session, self._channel, cols, rows)

    def kill(self) -> None:
        """Terminates the process. Its exit event still follows."""
        lib, session = self._guest._live()
        lib.guest_kill(session, self._channel)

    def wait(self, timeout: float = 30) -> RunResult:
        """Reads to the end and returns everything. Raises on an error event or timeout."""
        out, err = bytearray(), bytearray()
        deadline = time.monotonic() + timeout
        while True:
            event = self.read(max(0.0, deadline - time.monotonic()))
            if event is None:
                raise HyperWardError(
                    ErrorCode.TIMEOUT, f"process did not finish within {timeout} s"
                )
            if event.kind == "stdout":
                out += event.data
            elif event.kind == "stderr":
                err += event.data
            elif event.kind == "exit":
                assert event.exit_code is not None
                return RunResult(bytes(out), bytes(err), event.exit_code)
            else:
                raise HyperWardError(
                    ErrorCode.DISCONNECTED, event.message or "guest process failed"
                )

    def read_until(self, marker: bytes, timeout: float = 30) -> bytes:
        """Reads output until it contains marker (handy under a pty). Returns what was read."""
        seen = bytearray()
        deadline = time.monotonic() + timeout
        while marker not in seen:
            event = self.read(max(0.0, deadline - time.monotonic()))
            if event is None:
                raise HyperWardError(
                    ErrorCode.TIMEOUT,
                    f"no {marker!r} within {timeout} s; last output {bytes(seen[-200:])!r}",
                )
            if event.kind in ("exit", "error"):
                raise HyperWardError(
                    ErrorCode.DISCONNECTED,
                    f"process ended before {marker!r}; last output {bytes(seen[-200:])!r}",
                )
            seen += event.data
        return bytes(seen)


class Guest:
    """A connection to the agent in one VM. Closing it kills every process it started."""

    def __init__(self, lib: NativeLibrary, session: int) -> None:
        self._lib = lib
        self._session: int | None = session
        raw = lib.guest_hello(session)
        self.agent = AgentInfo(
            agent=raw["agent"], version=int(raw["version"]), os=raw["os"]
        )

    def _live(self) -> tuple[NativeLibrary, int]:
        if self._session is None:
            raise HyperWardError(ErrorCode.DISCONNECTED, "guest connection is closed")
        return self._lib, self._session

    def start(
        self,
        argv: list[str],
        *,
        cwd: str | None = None,
        pty: tuple[int, int] | None = None,
    ) -> GuestProcess:
        """Starts argv[0] with argv[1:] (quoted for the guest). pty=(cols, rows) gives it a terminal."""
        if not argv:
            raise ValueError("argv must name a program")
        lib, session = self._live()
        request = {
            "argv": list(argv),
            "cwd": cwd,
            "pty": None if pty is None else {"cols": pty[0], "rows": pty[1]},
        }
        return GuestProcess(self, lib.guest_start(session, request))

    def run(
        self,
        argv: list[str],
        *,
        stdin: bytes = b"",
        cwd: str | None = None,
        timeout: float = 30,
    ) -> RunResult:
        """Runs to completion with separate stdout and stderr."""
        process = self.start(argv, cwd=cwd)
        process.write(stdin)
        process.close_stdin()
        return process.wait(timeout)

    def close(self) -> None:
        if self._session is not None:
            session, self._session = self._session, None
            self._lib.guest_close(session)

    def __enter__(self) -> Guest:
        return self

    def __exit__(self, *exc: object) -> None:
        self.close()


def connect(
    vm: str | uuid.UUID, *, timeout: float = 10, lib: NativeLibrary | None = None
) -> Guest:
    """Connects to the agent in a VM given by name or id. Needs Hyper-V rights on the host."""
    lib = lib or load()
    vm_id = resolve(vm, lib)
    return Guest(lib, lib.guest_open(str(vm_id), int(timeout * 1000)))
