# Guest protocol flow control: design options

**Status: an owner decision (item 17 in `docs/plan.md`). Nothing here is implemented, and nothing should be until the owner picks an option.** This document sets out the problem with the measured numbers, what the current drop behaviour is and who depends on it, three options with wire sketches and the tests that would prove each, and a recommendation. It was written from the source at commit `b341cd4`; effort figures are a judgement, not a measurement.

## 1. The problem

The guest protocol (`src/HyperWard.Guest/Protocol.cs`, `docs/research/linux-agent-protocol.md`) has no flow control. A producer in the guest can send as fast as the transport takes bytes, and the consumer is a Python (or MCP) caller that reads one event per `guest_read` call.

Measured in `docs/performance.md` section 4 (loopback, Windows agent, 128 MiB per run): an unpaced producer got 34 MiB of 128 MiB to the Python reader (about 27 percent delivered, **about 73 percent lost**), at 158 MiB/s delivered. The lossless rate the Python reader can sustain is 249 MiB/s (base64, JSON and one ctypes call per 16 KiB event). The benchmark had to be paced (2 MiB, then wait for a one-byte acknowledgement) to pass its own byte count.

The loss is not on the wire. Look at where the bytes go:

- **The host's read loop never blocks.** `GuestClient.ReadLoopAsync` reads every frame off the socket and calls `GuestChannel.Deliver`, which calls `Buffer`. `Buffer` keeps the event only if the channel holds under `MaxBufferedBytes` (4 MiB), under `MaxBufferedEvents` (16,384) and the connection under `MaxSessionBufferedBytes` (16 MiB, `TryReserveBuffer`). Otherwise it adds the length to `_discardedBytes` and returns. Because the loop always drains the socket, the socket never fills, so the agent is never slowed.
- **The agents would slow down if the host stopped reading.** The Windows agent awaits each `SendAsync` under `_writeLock`, so a full socket blocks the pump, which stops reading the child's pipe, which blocks the child. The Linux agent queues frames in one FIFO and, at `OUT_SOFT_CAP` (1 MiB queued), stops polling the children's pipes and ptys (lossless backpressure); at `OUT_HARD_CAP` (8 MiB) it closes the connection; if the socket accepts no byte for `OUT_STALL_MS` (30 s) it closes the connection and kills the children.
- **Stdin has the opposite policy.** The Windows agent queues at most 4 MiB per channel (`MaxPendingStdinBytes`); past that it sends an Error and kills the child (the Linux agent does the same with `MAX_PENDING_STDIN`). That is a kill, not backpressure, and `docs/phase0.md` records it as a known, unfixed limit.

So the loss is a host-side policy (drop on overflow, report the total in the Exit message), chosen to bound the broker's memory and to keep the single read loop responsive for every channel.

## 2. What drop-on-overflow gives callers today, and who relies on it

| Behaviour | Who depends on it |
|---|---|
| A process never stops because nobody is reading it. A noisy process whose output is not read runs to completion; its excess is discarded; what survives is whatever fitted in the buffer when each frame arrived, so the hole can be anywhere. | Fire-and-forget `guest_exec`-style use: start, poll `guest_read` with short timeouts, ignore output. Under credit flow control the same process would stall once its window is full and stay stalled until read, killed, or the session's 15-minute idle expiry (`GuestSessionTable.DefaultIdleTimeout`) closes it and kills it. |
| One channel cannot hold up another. The read loop is shared, and a full channel costs the others nothing. | Multi-process sessions (up to 64 live channels, `MaxChannelsPerSession`); `Start` waits for `Started` on the same loop, and `Kill` answers must not wait behind someone else's unread output. |
| `guest_read` with a timeout answers `Timeout` (nothing arrived) and `NotFound` (channel finished), never "the producer is waiting for you". The final Exit event is always reachable because `Finish` queues it regardless of the buffer limits. | The Python binding's read loops, the MCP tools, and the race tests (`RaceTests`, commit `4ca7939`). |
| The Exit message says how many bytes were discarded: `"N bytes of output were discarded because it was not read quickly enough."` (`GuestHardeningTests`, `Sweep5Tests` assert the text and the totals.) | Anyone who checks completeness after the fact. It is a total with no position, so a consumer cannot tell where the hole is. |
| Pty mode: a terminal user who stops reading (a paused UI) must not wedge the shell, and Ctrl-C (Stdin) and Kill must still work. Memory is bounded on the Linux agent by the kernel pty buffer; on the host by the drop. | An interactive pty session; a pty that is never read is the common case for a forgotten session. |

The behaviours worth keeping under any option: bounded memory on the host and in the agent; Kill, Stdin, Resize and Exit never queued behind data; no channel starving another; a process killed or expired at the end.

## 3. Options

All three leave frame framing (`u32 length | u8 type | u32 channel | payload`, 1 MiB payload cap) unchanged.

### Option A: per-channel credit (window) flow control, negotiated by capability

**Idea.** The receiver grants the sender a byte window per channel and per direction. The sender sends data frames only while it holds credit and reads no more of the child's pipe when it has none. Control frames (Started, Exit, Error, Kill, Resize, empty Stdin) are not credited, so they are never stuck behind data. The host's buffer can then never exceed the window it granted, so `Buffer` never discards in this mode.

**Negotiation: do not bump the Hello version number alone.** The host today refuses any Hello version other than 1 or 2 (`GuestClient` constructor: `Hello.Version is not (MinProtocolVersion or MaxProtocolVersion)` throws `GuestException`). A new agent announcing 3 would be unusable by every old host. The version rule that exists is "the agent announces, the host adapts". That cannot carry an opt-in in the other direction, but unknown JSON members are ignored by both sides (`docs/research/linux-agent-protocol.md`, JSON shapes), so a capability can be negotiated in three steps with no break either way:

1. A new agent announces the capability in Hello while keeping the version: `{"agent":"hyperward-agent","version":2,"os":"...","features":["credit"]}`. An old host ignores `features`. (If the owner prefers a number, a version-3 Hello means a host change must ship first; see Compatibility.)
2. A new host that sees `credit` in `Hello.Features` adds a window to each Start: `{"file":"...","args":null,"cwd":null,"pty":null,"argv":[...],"window":1048576}`. An old agent never saw the member (and would ignore it).
3. An agent enables credit for a channel only if that channel's Start carried `window`. Otherwise it behaves exactly as today.

`GuestClient.MaxProtocolVersion` stays 2 in that design (or becomes 3 with the Hello version also announcing 3 for agents that need the member to be mandatory; see below).

**Wire format sketch.** One new frame type, `Window = 0x18`, in both directions, channel = the process channel, payload = `u32` little-endian credit increment in bytes, raw, not JSON (it is hot and fixed-size):

```
host -> agent   Window  ch=7  payload: 00 00 10 00     (grants 1 MiB more output to send on ch 7)
agent -> host   Window  ch=7  payload: 00 00 04 00     (grants 256 KiB more stdin to send on ch 7)
```

- The initial output window is `Start.window` (host to agent). The initial stdin window is `Start.stdin_window` if present (a second optional member), else stdin keeps the current behaviour (4 MiB cap and kill) for that channel.
- Cost of a data frame is its payload length plus 64, the same overhead the host already charges (`GuestChannel.EventOverheadBytes`). That makes the event count bounded as well as the byte count: 1 MiB divided by 64 is 16,384, exactly `MaxBufferedEvents`, so an unread window cannot exceed either limit.
- Stdout and Stderr draw on one credit pool per channel, which also bounds Stderr. The host returns credit when `GuestChannel.Read` removes an event (where `ReleaseBuffer` runs today), batched: send a `Window` when the pending return reaches a quarter of the window, and always when the channel's unread queue empties, so a slow reader does not stall for lack of an update.
- A host that receives data beyond its granted credit treats it as a protocol violation: `Fail("agent exceeded its window")` for that channel. The silent discard path stays only for non-credit channels.
- Session cap: the sum of live windows must stay under `MaxSessionBufferedBytes` (16 MiB). With up to 64 live channels the host cannot grant 1 MiB to each at Start. The host chooses the initial window from the session budget (for example 256 KiB, growing to 1 MiB as the budget allows) and withholds credit returns, rather than discarding, when the session is over budget. That is a design choice for the owner or the implementer; the sketch assumes 256 KiB initial, 1 MiB maximum.
- The end of a channel (Exit, Error) releases all of its credit accounting. Exit follows all output exactly as now; the agent sends it when its output for the channel has been sent, so an Exit never overtakes data.

**Agent changes.**

- Linux (`agent-linux/hyperward-agent.c`): add `out_credit` to `struct chan`. In `serve`, treat a channel with zero credit like the `paused` case: do not add its `out_fd`/`err_fd` to the poll set (the child blocks on its own pipe; for a pty, the kernel buffer is the queue). In the read step, cap `read` to `min(sizeof buf, credit - 64)`. Handle `T_WINDOW` in `handle_frame`: add the increment, saturating, and ignore it for an unknown channel. The existing outbound queue stays as the connection-level safety net. The difference is that with credit the host never stops reading the socket, so the queue stays near empty and `OUT_SOFT_CAP` and `OUT_HARD_CAP` should never be reached by data; `OUT_STALL_MS` then means only "the peer is dead", not "the peer is slow". Today a host that stops reading for 30 s because its caller is slow gets its whole connection closed and every child killed; under credit that case no longer arises from slow consumers. The existing pty end-of-output rule (`got_data`) must treat a zero-credit channel as "has data", as the `paused` case already does.
- Windows (`src/HyperWard.Agent`): `PipeProcess.Pump` and the pty pump call `onOutput(stream, data)` after `ReadAsync`. Give `Session` a per-channel credit counter and make the `onOutput` delegate wait on it (a per-channel `SemaphoreSlim`-style gate) before `SendAsync`, with the read size capped by the credit; add `FrameType.Window` handling in `RunAsync`'s switch (today the `default` branch answers an Error to an unknown type, so a v1 agent receiving a stray Window would answer an Error on that channel and end it at the host; this is why the host must send it only to a channel started with a `window`). The Windows agent would announce `features` and stay at Hello version 1 only if the owner wants it to speak this at all; otherwise it stays as is.
- Stdin direction: replace `MaxPendingStdinBytes` kill with credit granted by the agent as its per-channel queue drains (`QueueStdin`'s `Pending` counter is already the right quantity). Host `GuestChannel.Write` blocks while it has no credit, outside `_writeLock`, honouring the existing write timeout. This removes the `docs/phase0.md` "not fixed" kill.

**Host changes** (`HyperWard.Guest`): `FrameType.Window`; `HelloMessage.Features` (nullable, ignored when absent); `StartMessage.Window` and `StdinWindow` (omitted from JSON when null, like `Argv`); per-channel credit state in `GuestChannel`; credit return in `Read`; `Write` waits for stdin credit.

**What changes for callers.** A channel with credit blocks its process when the window is full. See section 2: a fire-and-forget caller will see processes that stall. This needs a per-start policy, which is an owner decision of its own: either credit is the default and `guest_start` gets an explicit `on_full: "drop"` escape, or drop stays the default and a caller who wants lossless asks for `flow: "credit"`. The session idle expiry (15 min) and `close` kill a stalled process.

**Compatibility.**

| Host \ Agent | old Windows agent (v1) | old Linux agent (v2, no features) | new agent (v2 + `features:["credit"]`) |
|---|---|---|---|
| old host | as today | as today | works, credit never enabled (host sends no `window`) |
| new host | no `features`, no `window` sent, drop as today | same | credit enabled per channel |

No row breaks. The version-number variant (Hello 3) breaks the old-host column for new agents, because old hosts refuse version 3; it would need the host shipped first and a deployment order.

**Tests that would prove it** (C# in `tests/HyperWard.Core.Tests`, Python in `agent-linux/tests/test_agent.py`):

1. Host unit: a channel started with a window receives frames totalling the window and no more; a frame past the window fails the channel with the violation message, and `_discardedBytes` stays 0.
2. Host unit: `Read` returns credit (`Window` frame appears on the fake stream) at the quarter-window batch and when the queue empties; no `Window` frame is sent to a channel started without a window.
3. Lossless large transfer: `scripts/bench.py` unpaced, 128 MiB, byte-exact, no "discarded" message (the test that fails today at 27 percent); both directions (`MaxPendingStdinBytes` no longer kills a producer that exceeds 4 MiB while the child reads slowly).
4. Non-interference: with channel 1 stalled at zero credit and unread, channel 2 starts, produces and exits normally; Kill on channel 1 works; its Exit arrives after its last data frame.
5. pty: a pty channel at zero credit still answers Ctrl-C (Stdin `0x03`), Resize and Kill; Exit after drain.
6. Linux agent (Python harness): with credit exhausted the agent stops reading the child pipe (child blocks on write, `test_pty_exit_with_output_still_queued` style), then resumes after a `Window`; the outbound queue stays below `OUT_SOFT_CAP`; the connection is not closed by `OUT_STALL_MS` while the host keeps reading the socket; it still is closed when the host stops reading (the existing stall test, unchanged).
7. Compatibility matrix: old-agent fakes (v1 Hello, v2 Hello without features) with the new host and a new agent with an old-host fake (Start without `window`) all behave as today; `GuestProtocolVersionTests`-style assertions on the exact Start JSON.
8. Fuzz: `fuzz_agent.py` gains zero, huge (saturating) and misdirected `Window` frames.
9. Idle expiry: a stalled channel's session is closed after the idle timeout, and the process is killed.

**Effort (a judgement, not a measurement):** host about 2 to 3 days; Linux agent about 2 days including the poll-set and pty end-of-output interaction; Windows agent about 2 days; stdin direction about 1 to 2 days more; tests and docs about 3 days. Roughly 2 to 3 weeks of one person's work, with the Linux pty rule and the session-budget policy as the likely sources of surprises.

### Option B: keep drop-on-overflow, add explicit in-order loss markers

**Idea.** Change only what the consumer sees. Where `Buffer` discards today, the host queues (or extends) a **gap marker** at that position in the event stream, so a reader knows where and how much was lost, instead of learning a total at the end. No wire change, no agent change, no negotiation.

**Sketch.** Add `GuestEventKind.Gap` to the enum (`GuestEvent(GuestEventKind.Gap, [], Message: null)` plus a count). On the first discard after a delivered event, queue one `Gap` event carrying a counter; further discards extend the counter on the queued marker (a mutable counter on the last queued event, or a single reserved slot per channel, so a flood of dropped frames costs one event). The marker is charged `EventOverheadBytes` from a small reserve outside `MaxBufferedBytes`, so it can always be queued. The existing Exit text stays (compatibility with the assertions in `GuestHardening` and `Sweep5` tests). The binding and the MCP `guest_read` result gain `{"kind":"gap","bytes":N}`; Python gets a field and docs.

```
events: stdout(16 KiB) stdout(16 KiB) gap(bytes=100663296) stdout(16 KiB) exit(code=0, "N bytes ... discarded")
```

**What it does and does not fix.** It does not stop the loss; it makes the loss locatable and in order, so a line-oriented or record-oriented consumer can resynchronise, and a consumer that needs everything knows to fail early (at the first gap, instead of at Exit). It needs no coordination with the agents and cannot break any combination of old and new components. A consumer that must have all bytes still has to read fast enough, or pace the producer (as `scripts/bench.py` does).

**Compatibility.** Full with v1 and v2 agents and old hosts: the frames are unchanged. The only break is for callers that switch over `GuestEventKind` exhaustively; a new enum member is an additive API change in `HyperWard.Guest`, and the C ABI and JSON surfaces must say what an unknown kind means (a Python caller sees a new `kind` value).

**Effect on the agents.** None. The Linux outbound queue (soft cap, hard cap, stall) and the Windows write lock behave as now; neither agent ever drops, because the host drains the socket.

**Tests that would prove it:**

1. Unit: with a tiny injected buffer limit, send N frames past the limit and assert the event order is data, one gap with the exact discarded count, data (after the reader frees space), exit, and that the totals equal `_discardedBytes` and the Exit message count.
2. A flood of 100,000 one-byte frames past the limit produces one gap event, not 100,000, and memory stays bounded (extends `Sweep5Tests` at lines 474 to 527).
3. The gap marker can be queued when the buffer is full (the reserve), and an Exit after a gap still arrives (`RaceTests`-style).
4. The `GuestSessionTable.Read` and Python/MCP surfaces return the new kind, with the existing "discarded" Exit message unchanged.
5. `scripts/bench.py` unpaced: the reader sees gap events whose byte counts plus delivered bytes equal 128 MiB exactly.

**Effort (a judgement):** about 1 to 2 days for the host change and tests, plus about a day for the binding, MCP and docs. Roughly 3 days.

### Option C: host-side backpressure by pausing socket reads

**Idea.** When a channel's buffer is full, `ReadLoopAsync` stops calling `Frame.ReadAsync` until the reader makes room. TCP and vsock then fill, and the agent's own existing backpressure (Windows: blocked `SendAsync`; Linux: the outbound queue reaching `OUT_SOFT_CAP`, which stops reading the children) slows the producer. No wire change and no agent change, and no loss.

**Why it is hazardous.** There is one socket and one reader for all channels, so the pause is per connection, not per channel:

- Head-of-line blocking: while channel 1 is full and unread, `Started` for a new channel, `Exit` for a finished one, and every channel's output wait behind it. `GuestSessionTable.Start` waits for `Started` (30 s default), so a caller that starts a second process while the first is unread gets a timeout; a caller that reads channel 2 to find out that channel 2 is blocked behind channel 1's backlog hangs.
- On the Windows agent a blocked write holds `_writeLock`, so all channels stall together; the host's `Kill` and `Stdin` frames still arrive but the replies cannot.
- On the Linux agent, a host that stops reading for 30 s (`OUT_STALL_MS`) makes the agent close the connection and kill every child. Option C turns a slow or absent consumer into a killed session after 30 seconds, unless the stall timer is changed to track progress only while the host is reading, which is a protocol-semantics change of its own. The Windows host side has its own 30 s write timeout (`GuestClient.DefaultWriteTimeout`) on the other direction.
- The 15-minute idle expiry closes a paused session and kills its processes.

It could be made safe by pausing only when a single channel is open (or by opt-in per session), but then it is a special case of Option A with worse failure modes.

**Compatibility.** Works with every agent; no negotiation. The behaviour differences are the ones above, and the broker contract (`guest_read` timeouts) changes because a read on a healthy channel can time out while another channel's backlog is draining.

**Tests that would prove it:**

1. Unpaced 128 MiB single-channel: byte-exact, no discard.
2. Two channels, one unread and full: the second still receives `Started`, output and `Exit` (this test fails by design and is the reason the option is not recommended; it shows the cost).
3. A reader that is absent for longer than `OUT_STALL_MS`: the Linux agent closes the connection (documented behaviour or changed), and the host reports the reason.
4. Kill on the stalled channel still takes effect and its Exit is delivered.

**Effort (a judgement):** about 2 days for the host, plus whatever it takes to design around the stall timer; the effort is small and the risk is the problem.

## 4. Comparison

| | A: credit, per channel | B: loss markers | C: pause socket reads |
|---|---|---|---|
| Stops the loss | yes, opt-in per channel | no, makes it visible and ordered | yes |
| Wire change | one frame type, three optional members | none | none |
| Agent change | both agents, plus the Linux poll set | none | none (but behaviour change on the Linux stall rule) |
| Old host with new agent | works (no window sent) | works | works |
| New host with old agent | works (no features seen) | works | works |
| Channel isolation | kept (control frames not credited) | kept | lost |
| Stdin kill at 4 MiB | can be removed | unchanged | unchanged |
| Behaviour of an unread noisy process | stalls at the window | runs on, excess dropped | stalls, and everything else stalls with it |
| Effort (judgement) | 2 to 3 weeks | about 3 days | about 2 days plus design risk |

## 5. Recommendation (the owner decides)

Do Option B now and decide on Option A with the evidence B produces. B is a few days of work, touches only `HyperWard.Guest` and the surfaces above it, cannot break any old or new peer, and turns the current silent hole into a located, countable event that callers and the benchmark can assert on. It also removes the argument that loss is invisible. Option A is the right design if a caller must move bulk data losslessly (file transfer through a guest process, large captures); the capability-flag negotiation lets it ship in the Linux agent first with no break for existing hosts, and the Linux agent's new outbound queue already implements the receiver-stalls-the-sender half of it, so most of the agent work is a per-channel credit counter in the poll loop. The decision it needs from the owner is the default for a channel nobody reads: stall (and be killed by idle expiry) or drop. Do not do Option C: its head-of-line blocking across channels and its interaction with the 30-second stall kill make a slow reader on one channel a problem for every other. If the owner wants no change, the current behaviour is documented in `docs/performance.md`, `docs/phase0.md` and this document, and the built default (drop and document) stays.

Questions for the owner:

1. Is lossless bulk transfer through a guest process a requirement, or is "read fast or pace the producer" acceptable? (Decides A versus B alone.)
2. If A: credit as the default for new channels with an explicit drop opt-out, or opt-in credit?
3. If A: negotiate by capability flag (recommended above, no host-first deployment order) or by Hello version 3?
4. Should the Windows agent get credit at all, or only the Linux agent (the Windows agent is already deployed)?
