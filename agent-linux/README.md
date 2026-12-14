# hyperward-agent (Linux)

The guest-side agent: one C file, no dependencies beyond libc, speaking the hyperward frame protocol over AF_VSOCK
(`docs/research/linux-agent-protocol.md`, `docs/research/linux-guests.md`).

## Build and test

| Command | What it does |
| --- | --- |
| `make` | static, stripped, hardened binary (`-Wall -Wextra -Werror`, stack protector, FORTIFY, full RELRO, noexecstack) |
| `make check` | builds it and runs `tests/test_agent.py` (needs a vsock-capable kernel: AF_VSOCK loopback, `VMADDR_CID_LOCAL`) |
| `make asan` | builds `hyperward-agent-asan` (AddressSanitizer + UndefinedBehaviorSanitizer, dynamic, `-O1 -g`) and runs the same tests under it |
| `make fuzz` | builds the sanitizer binary and runs `tests/fuzz_agent.py` against it |

The sanitizer build is not static (the sanitizer runtimes need the dynamic loader) and defines `HW_SANITIZE`, which
makes each connection process leave through `exit()` rather than `_exit()` so LeakSanitizer runs when a connection ends.
Needs gcc or clang with the sanitizer runtimes installed (`libasan`, `libubsan`).

## Outbound queue (a host that stops reading)

Each connection process has one outbound FIFO and a non-blocking socket; the poll loop adds `POLLOUT` on the socket
while anything is queued, so Kill, Resize, Stdin and Close frames are read and handled even when the host is not
reading. The wire format (protocol v2) is unchanged. Numbers (constants at the top of `hyperward-agent.c`):

| Limit | Value | When reached |
| --- | --- | --- |
| soft cap | 1 MiB queued | the agent stops reading the children's stdout/stderr/pty (lossless backpressure: the children block on their own full pipes, nothing is dropped or reordered); reading resumes when the queue falls below it |
| hard cap | 8 MiB queued | only reachable by small control frames (Started, Exit, Error) answering a host that sends requests and never reads; the connection is closed and its children are killed |
| stall timeout | 30 s (`--stall-ms N` overrides, for tests) | data is queued and the socket accepted no byte for that long: the peer is wedged, the connection is closed and its children are killed |

So a flooding child is never killed for the host's slowness alone: it is held, and Kill (or the stall timeout) ends it.
On any end of the connection the agent makes a best-effort 500 ms attempt to flush what is queued (so a final Error
reaches a reading host) before killing children. Tests: `test_unread_output_flood_*`, `test_stdin_still_works_while_output_is_backed_up`,
`test_wedged_host_is_disconnected_after_the_stall_timeout`, `test_too_many_unanswered_requests_close_the_connection`,
and the `sc_unread_flood` fuzz scenario.

## Fuzzer

`tests/fuzz_agent.py` opens one connection per scenario and sends hostile input: bad and huge frame lengths, truncated
frames, raw garbage, unknown frame types, mutated and structurally random Start JSON, invalid UTF-8, NULs in argv,
absurd Resize values (on pty and pipe channels), Kill and Stdin for unknown channels, duplicate Start ids, 1 MiB
frames, stdin floods to a process that does not read, a full channel table, and interleaved noise. After each one it
checks that:

- the listener is alive, and a connection that should survive still answers a probe;
- every Error, Started and Exit payload the agent produced is valid UTF-8 JSON;
- once the channels have exited, the connection process has its starting descriptor count and no child or zombie;
- after the client closes, the connection process exits and every announced pid is gone;
- the listener's descriptor count did not grow;
- the agent's stderr holds no sanitizer report.

Environment:

| Variable | Default | Meaning |
| --- | --- | --- |
| `HW_FUZZ_ITERATIONS` | 300 | number of scenarios |
| `HW_FUZZ_SEED` | random | integer seed; printed first, so a failure is replayed with the same value |
| `HW_AGENT` | built with gcc and the sanitizers | binary to test |

A failure prints `FAIL iteration N scenario <name> (seed S)` and exits 1.
