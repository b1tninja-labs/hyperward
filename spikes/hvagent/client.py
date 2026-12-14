"""Host-side client for hyperward-agent (spike 2, part 3). Standard library only.

Connects over a Hyper-V socket (socket.AF_HYPERV, Python 3.12+ on Windows) with no guest
credentials, or over loopback TCP for tests. Frame format is documented in
src/HyperWard.Agent/Protocol.cs.

    python client.py --vm hw-guest run cmd.exe /c ver
    python client.py --vm hw-guest hello
"""

from __future__ import annotations

import argparse
import json
import queue
import socket
import struct
import subprocess
import sys
import threading
from dataclasses import dataclass, field
from typing import Any

SERVICE_ID = "91546693-5ed0-457d-a6fb-eb9646751e08"
MAX_PAYLOAD = 1 << 20

HELLO = 0x01
START = 0x10
STARTED = 0x11
STDIN = 0x12
STDOUT = 0x13
STDERR = 0x14
EXIT = 0x15
RESIZE = 0x16
KILL = 0x17
ERROR = 0x1F

_HEADER = struct.Struct("<IBI")


class AgentError(Exception):
    pass


@dataclass(frozen=True)
class RunResult:
    stdout: bytes
    stderr: bytes
    exit_code: int


@dataclass
class Channel:
    """One process. Events are (type, payload) tuples; the stream ends with EXIT or ERROR."""

    client: AgentClient
    id: int
    events: queue.Queue[tuple[int, bytes]] = field(default_factory=queue.Queue)
    pid: int | None = None

    def write(self, data: bytes) -> None:
        if data:
            self.client._send(STDIN, self.id, data)

    def close_stdin(self) -> None:
        self.client._send(STDIN, self.id, b"")

    def resize(self, cols: int, rows: int) -> None:
        self.client._send(RESIZE, self.id, json.dumps({"cols": cols, "rows": rows}).encode())

    def kill(self) -> None:
        self.client._send(KILL, self.id, b"")

    def next_event(self, timeout: float | None = None) -> tuple[int, bytes]:
        try:
            return self.events.get(timeout=timeout)
        except queue.Empty:
            raise TimeoutError(f"channel {self.id}: no event within {timeout} s") from None

    def wait_started(self, timeout: float = 10) -> int:
        kind, payload = self.next_event(timeout)
        if kind == ERROR:
            raise AgentError(json.loads(payload)["message"])
        if kind != STARTED:
            raise AgentError(f"expected STARTED, got 0x{kind:02x}")
        self.pid = json.loads(payload)["pid"]
        return self.pid

    def collect(self, timeout: float = 30) -> RunResult:
        """Reads to the end of the channel."""
        out, err = bytearray(), bytearray()
        while True:
            kind, payload = self.next_event(timeout)
            if kind == STDOUT:
                out += payload
            elif kind == STDERR:
                err += payload
            elif kind == EXIT:
                return RunResult(bytes(out), bytes(err), json.loads(payload)["exit_code"])
            elif kind == ERROR:
                raise AgentError(json.loads(payload)["message"])

    def read_until(self, marker: bytes, timeout: float = 30) -> bytes:
        """Reads output until it contains marker (pty mode). Returns everything read."""
        seen = bytearray()
        while marker not in seen:
            kind, payload = self.next_event(timeout)
            if kind in (STDOUT, STDERR):
                seen += payload
            elif kind in (EXIT, ERROR):
                raise AgentError(f"channel ended before {marker!r}: {bytes(seen)[-500:]!r}")
        return bytes(seen)


class AgentClient:
    def __init__(self, sock: socket.socket) -> None:
        self._sock = sock
        self._send_lock = threading.Lock()
        self._channels: dict[int, Channel] = {}
        self._next = 0
        self._hello: queue.Queue[dict[str, Any] | BaseException] = queue.Queue()
        self._reader = threading.Thread(target=self._read_loop, daemon=True)
        self._reader.start()
        got = self._hello.get(timeout=15)
        if isinstance(got, BaseException):
            raise AgentError(f"no hello: {got}")
        self.hello = got

    @classmethod
    def connect_hv(cls, vm_id: str, service_id: str = SERVICE_ID, timeout: float = 10) -> AgentClient:
        sock = socket.socket(socket.AF_HYPERV, socket.SOCK_STREAM, socket.HV_PROTOCOL_RAW)
        sock.settimeout(timeout)
        sock.connect((vm_id, service_id))
        sock.settimeout(None)
        return cls(sock)

    @classmethod
    def connect_tcp(cls, port: int, timeout: float = 10) -> AgentClient:
        return cls(socket.create_connection(("127.0.0.1", port), timeout=timeout))

    def start(self, argv: list[str], *, pty: tuple[int, int] | None = None, cwd: str | None = None) -> Channel:
        self._next += 1
        channel = Channel(self, self._next)
        self._channels[channel.id] = channel
        message = {
            "file": argv[0],
            # MS C runtime quoting, which the guest process parses.
            "args": subprocess.list2cmdline(argv[1:]),
            "cwd": cwd,
            "pty": None if pty is None else {"cols": pty[0], "rows": pty[1]},
        }
        self._send(START, channel.id, json.dumps(message).encode())
        channel.wait_started()
        return channel

    def run(self, argv: list[str], stdin: bytes = b"", timeout: float = 30) -> RunResult:
        channel = self.start(argv)
        channel.write(stdin)
        channel.close_stdin()
        return channel.collect(timeout)

    def close(self) -> None:
        try:
            self._sock.shutdown(socket.SHUT_RDWR)
        except OSError:
            pass
        self._sock.close()

    def __enter__(self) -> AgentClient:
        return self

    def __exit__(self, *exc: object) -> None:
        self.close()

    def _send(self, kind: int, channel: int, payload: bytes) -> None:
        if len(payload) > MAX_PAYLOAD:
            raise ValueError("payload too large")
        frame = _HEADER.pack(5 + len(payload), kind, channel) + payload
        with self._send_lock:
            self._sock.sendall(frame)

    def _recv_exact(self, n: int) -> bytes | None:
        buf = bytearray()
        while len(buf) < n:
            chunk = self._sock.recv(n - len(buf))
            if not chunk:
                if buf:
                    raise AgentError("connection ended inside a frame")
                return None
            buf += chunk
        return bytes(buf)

    def _read_loop(self) -> None:
        try:
            while (header := self._recv_exact(_HEADER.size)) is not None:
                length, kind, channel_id = _HEADER.unpack(header)
                if length < 5 or length - 5 > MAX_PAYLOAD:
                    raise AgentError(f"bad frame length {length}")
                payload = self._recv_exact(length - 5) if length > 5 else b""
                if payload is None:
                    raise AgentError("connection ended inside a frame")
                if kind == HELLO:
                    self._hello.put(json.loads(payload))
                elif (channel := self._channels.get(channel_id)) is not None:
                    channel.events.put((kind, payload))
        except (OSError, AgentError) as exc:
            self._hello.put(exc)
        finally:
            for channel in self._channels.values():
                channel.events.put((ERROR, json.dumps({"message": "connection closed"}).encode()))


def _vm_id(name: str) -> str:
    out = subprocess.run(
        ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", f"(Get-VM -Name '{name}').Id.Guid"],
        capture_output=True, text=True, check=True,
    )
    return out.stdout.strip()


def main() -> int:
    parser = argparse.ArgumentParser()
    target = parser.add_mutually_exclusive_group(required=True)
    target.add_argument("--vm", help="VM name (looked up with Get-VM)")
    target.add_argument("--vm-id")
    target.add_argument("--tcp-port", type=int)
    parser.add_argument("command", choices=["hello", "run"])
    parser.add_argument("argv", nargs=argparse.REMAINDER)
    ns = parser.parse_args()

    if ns.tcp_port:
        client = AgentClient.connect_tcp(ns.tcp_port)
    else:
        client = AgentClient.connect_hv(ns.vm_id or _vm_id(ns.vm))
    with client:
        if ns.command == "hello":
            print(json.dumps(client.hello))
            return 0
        result = client.run(ns.argv)
        sys.stdout.buffer.write(result.stdout)
        sys.stderr.buffer.write(result.stderr)
        return result.exit_code


if __name__ == "__main__":
    sys.exit(main())
