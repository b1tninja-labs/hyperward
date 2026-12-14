"""Performance baseline for HyperWard (see docs/performance.md). Not part of the test suite.

Measures, against the in-memory backend and loopback only (no Hyper-V host is involved):

  abi        Python ctypes -> NativeAOT DLL: `list_vms` (hw_list_vms) and the bare `hw_abi_version` call, N calls each.
  broker     round trip over the broker's named pipe: `whoami` and `list_vms`, one client, then 16 clients at once.
  subscribe  time from a state change (the `vm_power` call returning) to the `subscribe` event arriving, default poll interval.
  guest      bytes per second through the guest protocol against hyperward-agent --tcp-loopback, read and write.

Everything it creates (config, audit log) lives under --out, which must be outside the repository.
The binaries come from `dotnet publish`; pass them as arguments (see docs/performance.md for the exact commands).

    python scripts/bench.py --out D:/temp/hwbench/out --dll D:/temp/hwbench/native/hyperward_native.dll \
        --broker D:/temp/hwbench/broker/hyperward-broker.exe --agent D:/temp/hwbench/agent/hyperward-agent.exe

Results are printed as JSON on stdout and written to <out>/bench.json. Latencies are milliseconds from time.perf_counter_ns().
"""

from __future__ import annotations

import argparse
import json
import os
import pathlib
import platform
import random
import re
import statistics
import subprocess
import sys
import threading
import time
import uuid
from typing import Any

REPO = pathlib.Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "python"))


def pct(samples: list[float], p: float) -> float:
    ordered = sorted(samples)
    index = min(len(ordered) - 1, max(0, int(round(p / 100 * len(ordered) + 0.5)) - 1))
    return ordered[index]


def summary(samples_ms: list[float]) -> dict[str, float | int]:
    return {
        "n": len(samples_ms),
        "min": round(min(samples_ms), 4),
        "p50": round(pct(samples_ms, 50), 4),
        "p95": round(pct(samples_ms, 95), 4),
        "p99": round(pct(samples_ms, 99), 4),
        "max": round(max(samples_ms), 4),
        "mean": round(statistics.fmean(samples_ms), 4),
    }


def machine() -> dict[str, Any]:
    info: dict[str, Any] = {
        "os": platform.platform(),
        "python": sys.version.split()[0],
        "arch": platform.machine(),
        "logical_cpus": os.cpu_count(),
    }
    try:
        out = subprocess.run(
            [
                "powershell",
                "-NoProfile",
                "-Command",
                "$c=Get-CimInstance Win32_Processor|Select-Object -First 1;"
                "$m=(Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory;"
                '"$($c.Name.Trim())|$($c.NumberOfCores)|$([math]::Round($m/1GB))"',
            ],
            capture_output=True,
            text=True,
            timeout=60,
        ).stdout.strip()
        name, cores, gib = out.split("|")
        info.update(cpu=name, physical_cores=int(cores), ram_gib=int(gib))
    except Exception:  # noqa: BLE001 - the description is best effort
        pass
    return info


# ---- abi ------------------------------------------------------------------------------------------


def bench_abi(dll: pathlib.Path, n: int) -> dict[str, Any]:
    os.environ.update(
        HYPERWARD_BACKEND="fake",
        HYPERWARD_TEST_HOOKS="1",
        HYPERWARD_POLICY="read,guest-exec",  # read once per process, so the guest phase needs it here too
        HYPERWARD_ALLOW_UNSAFE_DLL="1",
    )
    import ctypes

    from hyperward._native import NativeLibrary

    lib = NativeLibrary.from_path(dll)
    raw = lib._lib  # the ctypes handle: bare calls, no Python wrapper
    vms = lib.list_vms()

    for _ in range(500):  # warm up (the first call initialises the policy and backend)
        lib.list_vms()
        raw.hw_abi_version()

    def timed(fn: Any) -> list[float]:
        out: list[float] = []
        clock = time.perf_counter_ns
        for _ in range(n):
            t = clock()
            fn()
            out.append((clock() - t) / 1e6)
        return out

    def raw_list() -> None:
        out = ctypes.c_void_p()
        raw.hw_list_vms(ctypes.byref(out))
        raw.hw_free(out)

    return {
        "vms_in_fake_backend": len(vms),
        "n": n,
        "hw_abi_version_ms": summary(timed(raw.hw_abi_version)),
        "hw_list_vms_raw_ms (no json decode, with hw_free)": summary(timed(raw_list)),
        "NativeLibrary.list_vms_ms (decoded to VmInfo)": summary(timed(lib.list_vms)),
    }


# ---- broker ---------------------------------------------------------------------------------------


def my_sid() -> str:
    out = subprocess.run(
        ["whoami", "/user", "/fo", "csv", "/nh"], capture_output=True, text=True, check=True
    ).stdout
    match = re.search(r"S-1-[\d-]+", out)
    assert match, out
    return match.group(0)


class Broker:
    def __init__(self, exe: pathlib.Path, out: pathlib.Path, tiers: str) -> None:
        from hyperward import broker as broker_module

        self._broker_module = broker_module
        self.pipe = "hw-bench-" + uuid.uuid4().hex
        cfg_dir = out / self.pipe
        cfg_dir.mkdir(parents=True)
        subprocess.run(
            ["icacls", str(cfg_dir), "/inheritance:r", "/grant:r", f"*{my_sid()}:(OI)(CI)F"],
            capture_output=True,
            check=True,
        )
        config = cfg_dir / "broker.json"
        config.write_text(json.dumps({"callers": [{"sid": my_sid(), "tiers": tiers.split(",")}]}))
        env = {k: v for k, v in os.environ.items() if not k.startswith("HYPERWARD_")}
        self.proc = subprocess.Popen(
            [
                str(exe),
                "--config",
                str(config),
                "--audit-file",
                str(cfg_dir / "audit.jsonl"),
                "--pipe",
                self.pipe,
                "--fake",
                "--test-hooks",
            ],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            env=env,
        )
        deadline = time.monotonic() + 30
        while True:
            try:
                self.connect().policy_get()
                return
            except Exception:  # noqa: BLE001
                if time.monotonic() > deadline or self.proc.poll() is not None:
                    raise
                time.sleep(0.1)

    def connect(self) -> Any:
        return self._broker_module.connect(self.pipe, timeout=5)

    def stop(self) -> None:
        self.proc.kill()
        self.proc.wait()


def _client_loop(lib: Any, what: str, n: int, out: list[float], start: threading.Barrier | None) -> None:
    call = lib.whoami if what == "whoami" else lib.list_vms
    for _ in range(50):
        call()
    if start is not None:
        start.wait()
    clock = time.perf_counter_ns
    for _ in range(n):
        t = clock()
        call()
        out.append((clock() - t) / 1e6)


def bench_broker(exe: pathlib.Path, out: pathlib.Path, n: int, clients: int, per_client: int) -> dict[str, Any]:
    broker = Broker(exe, out, "read,operate")
    try:
        result: dict[str, Any] = {}
        for what in ("whoami", "list_vms"):
            samples: list[float] = []
            _client_loop(broker.connect(), what, n, samples, None)
            result[f"{what}_single_client_ms"] = summary(samples)

            libs = [broker.connect() for _ in range(clients)]
            per: list[list[float]] = [[] for _ in libs]
            barrier = threading.Barrier(clients + 1)
            threads = [
                threading.Thread(target=_client_loop, args=(libs[i], what, per_client, per[i], barrier))
                for i in range(clients)
            ]
            for t in threads:
                t.start()
            barrier.wait()
            began = time.perf_counter()
            for t in threads:
                t.join()
            wall = time.perf_counter() - began
            flat = [s for p in per for s in p]
            entry: dict[str, Any] = dict(summary(flat))
            entry["clients"] = clients
            entry["requests_per_second_total"] = round(len(flat) / wall, 1)
            result[f"{what}_{clients}_clients_ms"] = entry
        return result
    finally:
        broker.stop()


def bench_subscribe(exe: pathlib.Path, out: pathlib.Path, rounds: int) -> dict[str, Any]:
    from hyperward.power import power

    broker = Broker(exe, out, "read,operate")
    try:
        lib = broker.connect()
        vm = lib.list_vms()[0]
        subs = [lib.subscribe(read_timeout=30) for _ in range(2)]  # the default cap per caller is two
        poll_ms = subs[0].poll_ms
        samples: list[list[float]] = [[], []]
        action = "start"
        for _ in range(rounds):
            # Each event arrives right after a poll tick; without a random wait the next change would always land just after one.
            time.sleep(random.uniform(0, poll_ms / 1000))
            power(vm.id, action, lib=lib)
            t0 = time.perf_counter_ns()
            for i, sub in enumerate(subs):
                if sub.get(30) is None:
                    raise RuntimeError("no event within 30 s")
                samples[i].append((time.perf_counter_ns() - t0) / 1e6)
            action = "turn_off" if action == "start" else "start"
        for sub in subs:
            sub.close()
        return {
            "poll_ms_reported_by_broker": poll_ms,
            "rounds": rounds,
            "subscribers": 2,
            "change_to_event_ms_subscriber_1": summary(samples[0]),
            "change_to_event_ms_subscriber_2": summary(samples[1]),
        }
    finally:
        broker.stop()


# ---- guest ----------------------------------------------------------------------------------------


def bench_guest(dll: pathlib.Path, agent: pathlib.Path, mib: int) -> dict[str, Any]:
    os.environ.update(
        HYPERWARD_BACKEND="fake",
        HYPERWARD_TEST_HOOKS="1",
        HYPERWARD_POLICY="read,guest-exec",
        HYPERWARD_ALLOW_UNSAFE_DLL="1",
    )
    from hyperward import guest
    from hyperward._native import NativeLibrary

    proc = subprocess.Popen(
        [str(agent), "--tcp-loopback", "0"], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True
    )
    try:
        line = proc.stdout.readline() if proc.stdout else ""
        assert line.startswith("LISTENING 127.0.0.1:"), line
        os.environ["HYPERWARD_GUEST_LOOPBACK_TCP"] = line.rsplit(":", 1)[1].strip()
        lib = NativeLibrary.from_path(dll)
        total = mib * 1024 * 1024
        py = sys.executable
        result: dict[str, Any] = {"mib": mib}
        block = 2 * 1024 * 1024  # under the 4 MiB per-channel buffer, which discards output when the reader falls behind
        blocks = total // block
        with guest.connect("00000000-0000-0000-0000-000000000000", lib=lib) as g:
            # guest -> host, paced: the guest writes one block, then waits for a byte on stdin before the next, so nothing
            # is discarded by the host's bounded buffer (see "unpaced" below). Elapsed time includes the ack round trips.
            writer = (
                "import sys\nb=b'x'*65536\nfor _ in range(%d):\n for _ in range(%d): sys.stdout.buffer.write(b)\n"
                " sys.stdout.buffer.flush()\n sys.stdin.buffer.read(1)\n" % (blocks, block // 65536)
            )
            best_read, frames = 0.0, 0
            for _ in range(3):
                p = g.start([py, "-c", writer])
                got, n_events, in_block = 0, 0, 0
                t = time.perf_counter()
                while True:
                    ev = p.read(60)
                    assert ev is not None
                    if ev.kind == "stdout":
                        got += len(ev.data)
                        n_events += 1
                        in_block += len(ev.data)
                        if in_block >= block:
                            in_block -= block
                            p.write(b"k")
                    elif ev.kind == "exit":
                        break
                    elif ev.kind == "error":
                        raise RuntimeError(ev.message)
                rate = got / (1024 * 1024) / (time.perf_counter() - t)
                assert got == total, (got, total)
                if rate > best_read:
                    best_read, frames = rate, n_events
            result["guest_to_host_mib_per_s_best_of_3"] = round(best_read, 1)
            result["guest_to_host_stdout_events"] = frames
            result["guest_to_host_block_bytes"] = block

            # Unpaced, for the record: a guest that writes as fast as it can outruns this reader and the excess is discarded.
            unpaced = "import sys\nb=b'x'*65536\nfor _ in range(%d): sys.stdout.buffer.write(b)\nsys.stdout.buffer.flush()" % (
                total // 65536
            )
            p = g.start([py, "-c", unpaced])
            got = 0
            t = time.perf_counter()
            while True:
                ev = p.read(60)
                assert ev is not None
                if ev.kind == "stdout":
                    got += len(ev.data)
                elif ev.kind in ("exit", "error"):
                    break
            result["unpaced_guest_to_host"] = {
                "delivered_bytes": got,
                "sent_bytes": total,
                "mib_per_s_delivered": round(got / (1024 * 1024) / (time.perf_counter() - t), 1),
            }

            # host -> guest, paced: the guest prints a line after each block it has read in full; the host waits for it.
            reader = (
                "import sys\nfor _ in range(%d):\n n=0\n while n<%d:\n  d=sys.stdin.buffer.read(%d-n)\n  if not d: sys.exit(3)\n"
                "  n+=len(d)\n print('k',flush=True)\n" % (blocks, block, block)
            )
            chunk = b"y" * 32768
            best_write = 0.0
            for _ in range(3):
                p = g.start([py, "-c", reader])
                t = time.perf_counter()
                for _ in range(blocks):
                    for _ in range(block // len(chunk)):
                        p.write(chunk)
                    ev = p.read(60)
                    assert ev is not None and ev.kind == "stdout", ev
                p.close_stdin()
                done = p.wait(60)
                rate = total / (1024 * 1024) / (time.perf_counter() - t)
                assert done.exit_code == 0, done
                best_write = max(best_write, rate)
            result["host_to_guest_mib_per_s_best_of_3"] = round(best_write, 1)
            result["host_to_guest_write_chunk_bytes"] = len(chunk)
        return result
    finally:
        proc.kill()
        proc.wait()


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", required=True, type=pathlib.Path, help="scratch and results directory, outside the repository")
    ap.add_argument("--dll", type=pathlib.Path)
    ap.add_argument("--broker", type=pathlib.Path)
    ap.add_argument("--agent", type=pathlib.Path)
    ap.add_argument("--only", choices=["abi", "broker", "subscribe", "guest"], action="append")
    ap.add_argument("--abi-n", type=int, default=10000)
    ap.add_argument("--broker-n", type=int, default=5000)
    ap.add_argument("--clients", type=int, default=16)
    ap.add_argument("--per-client", type=int, default=1000)
    ap.add_argument("--sub-rounds", type=int, default=20)
    ap.add_argument("--guest-mib", type=int, default=128)
    a = ap.parse_args()
    out = a.out.resolve()
    if REPO in out.parents or out == REPO:
        ap.error("--out must be outside the repository")
    out.mkdir(parents=True, exist_ok=True)
    want = set(a.only or ["abi", "broker", "subscribe", "guest"])

    results: dict[str, Any] = {
        "machine": machine(),
        "date": time.strftime("%Y-%m-%d"),
        "backend": "in-memory fake, loopback only",
    }
    if "abi" in want:
        results["abi"] = bench_abi(a.dll, a.abi_n)
    if "broker" in want:
        results["broker"] = bench_broker(a.broker, out, a.broker_n, a.clients, a.per_client)
    if "subscribe" in want:
        results["subscribe"] = bench_subscribe(a.broker, out, a.sub_rounds)
    if "guest" in want:
        results["guest"] = bench_guest(a.dll, a.agent, a.guest_mib)
    text = json.dumps(results, indent=2)
    (out / "bench.json").write_text(text)
    print(text)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
