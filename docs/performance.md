# Performance baseline

**Status: record, measured 2026-12-03; re-measured once on 2026-12-16 (last section).** Everything here was measured against the in-memory backend (`HYPERWARD_BACKEND=fake`, `hyperward-broker --fake`) and over loopback. **Nothing here says how fast Hyper-V is**: no VM, no WMI call and no Hyper-V socket was involved, so every figure below is the cost of HyperWard's own layers (ctypes, the C ABI, JSON, the pipe, the broker's policy check and audit write, the guest protocol) and nothing else. A real host adds the WMI round trip to each of these.

## Machine

AMD Ryzen 9 9950X3D (16 cores, 32 logical), 126 GiB RAM, Windows 11 (10.0.26300), CPython 3.14.3, .NET SDK 10.0.403. DLL and agent are NativeAOT `win-x64` Release publishes; the broker is a framework-dependent Release publish. Other load on the machine was not controlled (a developer desktop with other work idle in the background), so treat the tails (p99, max) as indicative.

## How to reproduce

`scripts/bench.py` (not part of the test suite; it writes only under `--out`, which it refuses to place inside the repository):

    dotnet publish src/HyperWard.Native -c Release -r win-x64 -o D:\temp\hwbench\native
    dotnet publish src/HyperWard.Agent  -c Release -r win-x64 -o D:\temp\hwbench\agent
    dotnet publish src/HyperWard.Broker -c Release -o D:\temp\hwbench\broker
    python scripts\bench.py --out D:\temp\hwbench\out `
        --dll D:\temp\hwbench\native\hyperward_native.dll `
        --broker D:\temp\hwbench\broker\hyperward-broker.exe `
        --agent D:\temp\hwbench\agent\hyperward-agent.exe

(NativeAOT needs `vswhere.exe` on the PATH; see the README's Building section.) `--only abi|broker|subscribe|guest` selects a part. The results are printed as JSON and written to `<out>\bench.json`. Latencies are from `time.perf_counter_ns()` around each call, in milliseconds.

## 1. C ABI call overhead through Python ctypes

`list_vms` against the fake backend (one VM in it), N = 10,000 calls after 500 warm-up calls, one thread. "Raw" is `hw_list_vms` plus `hw_free` through ctypes with no JSON decoding; "wrapper" is `NativeLibrary.list_vms()`, which also decodes the JSON into `VmInfo` objects.

| Call | p50 | p95 | p99 | max |
|---|---|---|---|---|
| `hw_abi_version` (bare ctypes call, no work in the DLL) | 0.1 us | 0.2 us | 0.2 us | 7.9 us |
| `hw_list_vms` + `hw_free`, raw | 0.9 us | 1.0 us | 3.3 us | 49 us |
| `NativeLibrary.list_vms()` | 4.1 us | 5.5 us | 8.5 us | 127 us |

So the boundary itself costs well under a microsecond, and most of the wrapper's 4 microseconds is Python (JSON decode and building the model objects). The numbers are for a one-VM list; they grow with the JSON.

## 2. Broker round trip over the named pipe

`hyperward-broker --fake --test-hooks` with an audit file, the caller holding `read,operate`. Each client is a `BrokerLibrary` from `hyperward.broker.connect`, one request in flight at a time. Single client: 5,000 calls after 50 warm-up calls. Sixteen clients: 16 Python threads, 1,000 calls each, started together; the figures are per call over all 16,000.

| Operation | Clients | p50 | p95 | p99 | max | Total requests/s |
|---|---|---|---|---|---|---|
| `whoami` | 1 | 1.59 ms | 2.69 ms | 3.45 ms | 12.2 ms | about 540 (1 / mean) |
| `list_vms` | 1 | 1.35 ms | 2.41 ms | 3.19 ms | 11.8 ms | about 610 (1 / mean) |
| `whoami` | 16 | 24.7 ms | 33.3 ms | 35.5 ms | 51.2 ms | 623 |
| `list_vms` | 16 | 24.5 ms | 25.1 ms | 27.8 ms | 34.0 ms | 652 |

Reading it: one client gets about 1.4 to 1.6 ms per request, and sixteen clients together get the same total rate (about 620 to 650 requests per second), so each of them waits about sixteen times as long. The broker is therefore serving requests at a fixed rate of about 1.5 ms each, one after another, whatever the number of connections; the request itself is trivial, so the cost is in what every request does. The code comments say a request that writes an audit record waits for a flushed write (see `docs/stress.md`), which fits a per-request cost of this size, but this baseline did not test that explanation (no run without the audit file). The Python threads share one GIL; the client side is cheap next to 1.5 ms, but it is not zero. This is not a ceiling of the machine: a request that goes through to Hyper-V will cost more than this floor.

## 3. Subscribe event latency

Two subscribers on one broker (the per-caller cap), the broker's default poll interval of 2,000 ms (reported by the broker as `poll_ms`). 40 rounds: wait a random 0 to 2 s (so the change lands at a random point in the poll cycle; without this, each change follows an event and always lands just after a poll), toggle the fake VM with `vm_power` start and turn_off, and time from `vm_power` returning to the event arriving at each subscriber.

| | min | p50 | p95 | p99 | max |
|---|---|---|---|---|---|
| change to event, subscriber 1 | 20 ms | 1,077 ms | 1,955 ms | 1,977 ms | 1,977 ms |
| change to event, subscriber 2 | 20 ms | 1,077 ms | 1,955 ms | 1,977 ms | 1,977 ms |

The latency is the wait for the next poll: roughly uniform from 0 to the poll interval (mean 1.1 s), and the two subscribers see an event at the same moment to within a fraction of a millisecond, because the hub polls once however many subscribers there are and fans the change out. Delivery after the poll notices is tens of milliseconds at most here. The way to lower it is a shorter `EventPollInterval` or a WMI event source (neither measured; `docs/event-source.md`).

## 4. Guest frame throughput over loopback

Python, through the DLL's C ABI, to `hyperward-agent.exe --tcp-loopback` on the same machine; the guest process is `python -c`. 128 MiB per run, best of three. This is the full path: base64 and JSON in the binding, the C# client, TCP loopback, the agent, the child's pipe.

| Direction | MiB/s | Notes |
|---|---|---|
| guest to host (child writes stdout, host reads events) | 249 | 8,192 stdout events for 128 MiB (16 KiB each), paced as below |
| host to guest (host writes stdin in 32 KiB chunks) | 817 | paced as below |

**Both runs are paced, and the reason is a finding, not a trick.** The protocol has no flow control, and the host's per-channel buffer is bounded (4 MiB, `GuestChannel.MaxBufferedBytes`); output beyond it is discarded and stdin beyond 4 MiB pending in the agent is refused (`MaxPendingStdinBytes`). An unpaced guest that writes as fast as it can lost most of its output to a reader this slow: in the same run, 34 MiB of the 128 MiB sent (about 27 percent) reached the Python reader, at 158 MiB/s delivered. The first, unpaced version of this benchmark failed its own byte count for that reason. So the figures above are for a producer that sends 2 MiB, then waits for a one-byte acknowledgement from the other side; elapsed time includes those round trips. A consumer that needs the whole of a large output must keep up or the producer must pace itself; the throughput a lossless reader can sustain on this machine is the 249 MiB/s, limited by the Python reader (base64 decode and one ctypes call per 16 KiB event).

## What was not measured

Hyper-V or WMI latency of any operation; Hyper-V socket (vsock) throughput; the cost of `delete_vm` approvals; larger VM lists; a broker with the audit file on slow storage; memory and handle growth (see `docs/stress.md` for those); ARM64 (see `docs/platforms.md`); a second run to estimate run-to-run spread. One full run was made, plus a separate 40-round subscribe run after the random wait was added; an earlier subscribe run without the random wait gave a p50 of 1,995 ms for the reason given above and is not used. One full `dotnet test` run during this work had a single failure, `ExpectStateTests.RequestsForOtherVmsAreNotHeldBehindASlowOne`, which passed alone (timing-sensitive; `docs/plan.md` already records one such flake).


## Re-measurement 2026-12-16

One more full `scripts/bench.py` run at commit `8519472` (branch `fan-flake`), same machine and same procedure as above (DLL, agent and broker published to `D:\temp\hwbench-fan`; in-memory backend and loopback only, no Hyper-V). **The host was loaded by other processes**: other agents were running `cargo`/`rustc` builds (6 such processes just before the run and 11 just after, CPU about 34 percent in a single sample before it), so the tails and the throughput figures are worse than a quiet machine would give and should not replace the 2026-12-03 record. The subscribe part ran 20 rounds, not 40. One run only; no run-to-run spread was estimated.

| Figure | 2026-12-03 | 2026-12-16 |
|---|---|---|
| `hw_abi_version`, p50 / p99 | 0.1 us / 0.2 us | 0.1 us / 0.3 us |
| `hw_list_vms` raw, p50 / p99 | 0.9 us / 3.3 us | 1.0 us / 4.2 us |
| `NativeLibrary.list_vms()`, p50 / p99 | 4.1 us / 8.5 us | 4.2 us / 9.5 us |
| broker `whoami`, 1 client, p50 / p99 / max | 1.59 / 3.45 / 12.2 ms | 1.47 / 13.1 / 142.7 ms |
| broker `list_vms`, 1 client, p50 / p99 / max | 1.35 / 3.19 / 11.8 ms | 1.62 / 5.7 / 77.0 ms |
| broker `whoami`, 16 clients, p50 / p99, total req/s | 24.7 / 35.5 ms, 623 | 24.0 / 40.6 ms, 643 |
| broker `list_vms`, 16 clients, p50 / p99 / max, total req/s | 24.5 / 27.8 / 34.0 ms, 652 | 24.8 / 170.0 / 816.7 ms, 482 |
| subscribe change to event, p50 / p95 | 1,077 / 1,955 ms | 1,230 / 1,950 ms (20 rounds) |
| guest to host, paced, MiB/s (best of 3) | 249 | 205 |
| host to guest, paced, MiB/s (best of 3) | 817 | 250 |
| guest to host, unpaced, delivered | 34 MiB of 128 (about 27 percent), 158 MiB/s | 68 MiB of 128 (about 55 percent), 122 MiB/s |

What this says: the single-call and median figures (the ABI boundary, the broker's per-request cost of about 1.5 ms and its fixed rate of about 640 requests per second at sixteen clients) reproduce. The tails are much worse, and the 16-client `list_vms` total rate and the host-to-guest throughput (817 down to 250 MiB/s) fell by more than the machine's load would obviously explain for the first and not at all obviously for the second; with one run on a busy host this is not evidence of a regression in either direction, and the cause was not investigated. The loss under an unpaced guest differs from the earlier run (55 percent delivered against 27) for the same reason: it depends on how fast the Python reader keeps up. The raw results are in `D:\temp\hwbench-fan\out\bench.json`, outside the repository.
