# Stress and soak test

`tests/HyperWard.Core.Tests/StressTests.cs` drives a real broker over a real named pipe, with the in-memory backend, the way a
crowd of misbehaving callers would. It runs with the rest of `dotnet test` (in the serial collection, so nothing else shares the
process while it measures) and takes about ten seconds by default.

## What the clients do

64 connections at once, all as the same caller (the test's own account), so every per-caller cap is shared by all of them:

- 48 mixed clients: `list_vms`, `whoami`, `capabilities`, `get_vm_settings`, `list_checkpoints`, `audit_tail`, `vm_power`, a checkpoint
  made and deleted, `create_vm` until the VM cap (12) refuses, unknown operations, and a request for an unknown id whose reply must
  name that id (a reply delivered to the wrong request would not). They reconnect now and then, and end with one more request
  followed by a short silence, which would show a second reply to any request.
- 6 subscribers that subscribe, read a few events and leave without a word, or write a request on the subscription first. The cap is 2.
- 4 hostile clients: lines that are not requests (not JSON, wrong shapes, repeated members, deep nesting, control characters)
  and lines over the 64 KiB limit.
- 4 stalling clients: half a request, a pause, then the rest; or half a request and a vanishing connection. One holds half a frame for
  the whole round.
- 2 approvers: ask for `delete_vm` (which needs approval), have the operator approve it on the admin pipe, repeat the request,
  and check that no more than `approval_max_pending` (5) approvals are ever pending.

After the load the test asks for more distinct approvals than the cap allows, and tries to take one more subscription than the cap
allows, once every client has gone (a slot a dead client left taken would show here).

## What is asserted

- Every request sent got exactly one reply, or ended its connection (an oversize line, the only intended case). No reply is an
  `Internal` error, and none went to the wrong request.
- The audit file (read from disk after the broker stops) holds one `outcome` record per answered request, never fewer, and no more
  than the answered requests plus the half-frames that were abandoned: the broker answers an unterminated last line when the stream
  ends, and the writer is gone by then. One `ended` record per subscription. `seq` is 1..N without a gap, every `rid` is unique, and every
  `started` record has its `outcome`.
- Caps: never more VMs than `vms=`, never more live subscriptions than `max_subscriptions_per_caller`, never more pending
  approvals than `approval_max_pending`, and each cap was actually reached.
- Process handles, threads and managed memory (forced full GC) after a warm-up round, after the main round and after a tail
  round. The whole run must stay within a generous bound; the tail round, which has nothing left to warm up, must add next to nothing
  (a thread the pool added costs a few handles, so the handle bound is relative to the thread growth).
- No `TaskScheduler.UnobservedTaskException` after a forced GC, and no `internal error` or audit write failure in the broker's own log.

Nothing asserted depends on how fast the run went; the counts it saw are written to the test output.

## Running it longer

`HYPERWARD_STRESS_SECONDS` is the total seconds of load (default 3, split 1:2:1 into warm-up, main and tail rounds, each at least
0.75 s, 1.5 s for the main one):

    $env:HYPERWARD_STRESS_SECONDS = 60
    dotnet test tests/HyperWard.Core.Tests --filter "FullyQualifiedName~StressTests" --logger "console;verbosity=detailed"

## Measured (60 s, one development machine)

About 8,950 requests answered, 79 oversize disconnects, 250 subscriptions granted and 836 refused at the cap, 9,134 outcome
records (the 8,953 answers plus 181 of the 182 abandoned half-frames), handles 659 -> 760 -> 763, threads 72 -> 90 -> 90, managed
heap 14.2 -> 15.3 -> 15.4 MiB. The growth in handles tracks the thread pool's
(the broker handles each request synchronously on a pool thread, and a request that writes an audit record waits for a flushed
write), not the request count.
