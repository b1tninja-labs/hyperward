"""A stand-in for pxeserve that speaks only the contract in pxekit docs/hyperward-contract.md, for scripts/lab/pxe_lab.py's tests.

It opens no socket and serves nothing. It checks its arguments like the real one (a full-DHCP start needs the switch and
the guard word, the root and the boot files must exist), prints `config` for --print-config, prints `ready`, writes the
decision lines a booting guest would cause to the --log-file, and stops on `quit` on standard input or on the stop file.

The environment variable FAKE_PXESERVE picks a behaviour: ok (default), silent (ready, no decision lines), no_ready (never
prints ready), bind_fail (error kind bind, exit 3), ignore_quit (never stops: the caller must kill it), refuse (a
refused line for the guest after the offer).
"""

from __future__ import annotations

import json
import os
import pathlib
import sys
import threading
import time

MAC = "00:15:5d:aa:00:01"
WITH_VALUE = {
    "--bind",
    "--root",
    "--mode",
    "--switch",
    "--i-am-the-only-dhcp-server",
    "--arch",
    "--http-boot-url",
    "--http-port",
    "--log-file",
    "--config",
}


def emit(obj: dict[str, object]) -> None:
    print(json.dumps(obj), flush=True)


def fail(kind: str, message: str, code: int) -> None:
    emit({"event": "error", "kind": kind, "message": message, "exit": code})
    sys.exit(code)


def parse(argv: list[str]) -> tuple[dict[str, list[str]], set[str]]:
    values: dict[str, list[str]] = {}
    flags: set[str] = set()
    i = 0
    while i < len(argv):
        a = argv[i]
        if a in WITH_VALUE and i + 1 < len(argv):
            values.setdefault(a, []).append(argv[i + 1])
            i += 2
        elif a in ("--print-config", "--quiet"):
            flags.add(a)
            i += 1
        else:
            fail("usage", f"unknown argument {a[:40]!r}", 2)
    return values, flags


def main() -> None:
    values, flags = parse(sys.argv[1:])
    behaviour = os.environ.get("FAKE_PXESERVE", "ok")
    binds = values.get("--bind", [])
    root = pathlib.Path(values.get("--root", ["."])[0])
    mode = values.get("--mode", ["proxydhcp"])[0]
    switch = values.get("--switch", [None])[0]
    if mode == "dhcp" and (
        switch is None
        or values.get("--i-am-the-only-dhcp-server")
        != ["no-other-dhcp-server-on-this-switch"]
    ):
        fail("config", "full DHCP needs --switch and --i-am-the-only-dhcp-server", 2)
    if not root.is_dir():
        fail("config", "root is not a directory", 2)
    arch = dict(item.split("=", 1) for item in values.get("--arch", []))
    http = dict(item.split("=", 1) for item in values.get("--http-boot-url", []))
    for name in arch.values():
        if not (root / name).is_file():
            fail("config", f"boot file {name} is not in the root", 2)
    if http:
        for url in http.values():
            if not (root / url.rsplit("/", 1)[1]).is_file():
                fail("config", "the http boot file is not in the root", 2)
    log_file = values.get("--log-file", [None])[0]
    http_port = int(values.get("--http-port", ["80"])[0])
    ports = {
        "dhcp": 67,
        "dhcp_client": 68,
        "tftp": 69,
        "proxy": 4011,
        "http": http_port,
        "dhcp6": 547,
    }
    stop_file = os.environ.get("PXESERVE_STOP_FILE")
    if "--print-config" in flags:
        emit(
            {
                "event": "config", "mode": mode, "binds": binds, "root": str(root), "switch": switch, "ports": ports,
                "arch": arch, "http_boot": http, "log_file": log_file, "stop_file": stop_file,
            }
        )  # fmt: skip
        return
    if stop_file and pathlib.Path(stop_file).exists():
        fail("stop_file", "the stop file already exists", 2)
    if behaviour == "bind_fail":
        fail("bind", "cannot bind DHCP on UDP: address not assigned", 3)
    if behaviour == "no_ready":
        time.sleep(600)
        return
    emit(
        {
            "event": "ready", "mode": mode, "binds": binds, "root": str(root), "switch": switch,
            "ports": {**ports, "proxy": None, "dhcp6": None}, "log_file": log_file, "stop_file": stop_file, "pid": os.getpid(),
        }
    )  # fmt: skip
    started = time.monotonic()

    def guest() -> None:
        if not log_file or behaviour in ("silent", "no_decisions"):
            return
        time.sleep(0.3)
        n = int(next(iter(http or arch)))
        file_name = (
            (next(iter(http.values())).rsplit("/", 1)[1]) if http else arch[str(n)]
        )
        base = f'peer="192.168.77.100:68" mac="{MAC}" xid=0x1234abcd'
        lines = [
            f'ts=2026-01-02T03:04:05.000Z proto=dhcp {base} class="PXEClient" arch="{n}" decision=offered reason="lease"',
            f'ts=2026-01-02T03:04:06.000Z proto={"http" if http else "tftp"} {base} file="{file_name}" decision=served reason="done"',
        ]
        if behaviour == "refuse":
            lines.append(
                f'ts=2026-01-02T03:04:07.000Z proto=tftp {base} file="other.bin" decision=refused reason="not found"'
            )
        with open(log_file, "a", encoding="utf-8") as handle:
            for line in lines:
                handle.write(line + "\n")
                handle.flush()

    threading.Thread(target=guest, daemon=True).start()

    def stopped(reason: str) -> None:
        emit(
            {
                "event": "stopped",
                "reason": reason,
                "joined": 6,
                "detached": 0,
                "elapsed_ms": int((time.monotonic() - started) * 1000),
                "pid": os.getpid(),
                "exit": 0,
            }
        )
        os._exit(0)

    if stop_file:
        while not pathlib.Path(stop_file).exists():
            time.sleep(0.1)
        stopped("stop_file")
    for line in sys.stdin:
        if line.strip() in ("quit", "q", "stop", "exit") and behaviour != "ignore_quit":
            stopped("stdin")
    # End of file on standard input does not stop the real server either.
    while True:
        time.sleep(1)


if __name__ == "__main__":
    main()
