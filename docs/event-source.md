# VM event source for `subscribe`

## What exists

`VmEventHub` (`src/HyperWard.Broker/VmEventHub.cs`) takes an optional `IVmEventSource`. The source pushes `VmChange(Id, Vm?)` (the VM as it now
is, or null for a deletion). The hub applies each change to its last-known table under the same lock the poll uses, offers it to subscribers
(scope check, bounded queue of 256, per-caller cap: unchanged), and suppresses anything that leaves state and name as they were, so a duplicate
event, or an event for a change a poll already saw, reports nothing.

Polling stays in two roles:

- **Resync.** With a healthy source the timer polls `ListVms` only every `resync` (30 s by default). Events can be lost; a poll reports any
  difference as an ordinary event.
- **Fallback.** If `Start` throws, or the source calls its failure callback, the hub logs once and polls every `EventPollInterval` for the life of
  the hub. The source is started at the first subscription and stopped when the last subscriber leaves.

Status: the abstraction and the hub logic are **verified by unit tests with a fake source** (`tests/HyperWard.Core.Tests/EventSourceTests.cs`). A WMI source now exists behind an opt-in switch (see "The WMI source" below); with the switch unset the broker polls exactly as before.

## Why there is no WMI source

A WMI-driven source (`SELECT * FROM __InstanceModificationEvent WITHIN n WHERE TargetInstance ISA 'Msvm_ComputerSystem'`, plus creation and
deletion events) was **not written** when this document began. nativecim (`D:\code\nativecim\src\NativeCim`: `MiApplication`, `MiSession`, `MiInstance`, `Interop`) has no
indication or event subscription API; a search for notification, indication, subscribe and sink finds nothing. nativecim was not modified.

## What nativecim would need

nativecim wraps MI (`mi.h`, the Management Infrastructure API), whose subscription call is `MI_Session_Subscribe`. The wrapper needs:

1. **P/Invoke for `MI_Session_Subscribe`** (on the `MI_Session` function table, `mi.h`), with `MI_SubscriptionDeliveryOptions`
   (`MI_Application_NewSubscriptionDeliveryOptions`, plus `MI_SubscriptionDeliveryOptions_SetString/SetNumber` as needed), the query dialect
   `WQL`, namespace `root\virtualization\v2`, and a query for `Msvm_ComputerSystem` modification, creation and deletion.
2. **A native callback for `MI_Callbacks.indicationResult`** (and `completion`): a `[UnmanagedCallersOnly]` function pointer matching the
   `MI_IndicationResultCallback` signature, reached from the MI worker thread, with a `GCHandle` or context pointer to find the managed object.
   It must be AOT-compatible (the project has `IsAotCompatible`).
3. **A managed subscription type**, for example `MiSubscription : IDisposable`, with `event Action<MiInstance>` (or a `ChannelReader`) for
   results, an `Error` event for `completion` with a non-OK result code, and `Dispose` that calls `MI_Operation_Cancel` / `MI_Operation_Close` and
   waits for the completion callback before freeing the callback context (a callback after free is a crash).
4. **Instance lifetime rules**: the `MI_Instance` passed to `indicationResult` is valid only inside the callback unless cloned
   (`MI_Instance_Clone`); `MiInstance` must be constructible from a clone, or the callback must copy the properties it needs.
5. **Property access for `TargetInstance`**: an indication wraps the changed object in an embedded instance property (`TargetInstance`;
   `PreviousInstance` for modification). `MiInstance` needs a getter for an instance-typed property that returns a wrapped `MiInstance`.

Then `HyperWard.Wmi` can add `WmiVmEventSource : IVmEventSource`: `Start` opens the subscription and on each indication maps
`TargetInstance` (`Name` = VM GUID, `ElementName`, `EnabledState`, `OtherEnabledState`) through the same mapping `VmMapper` uses for `ListVms`
(an event does not carry processor or memory counts, so the source should call `ListVms`-equivalent per-VM fetch, or the hub should treat only
id, name and state as significant, which it already does). A deletion indication maps to `VmChange(id, null)`; the completion callback with an
error maps to the failure callback. Caveats to verify on a real host: `Msvm_ComputerSystem` also represents the host itself (skip it, as
`ListVms` does), and a state change can arrive as several modification events.

Status when it exists: **written, not verified** until run against a real Hyper-V host (nothing in this repository was run against one for
this change).

## The WMI source

nativecim (now CimSharp, the `ext/CimSharp` submodule) has `MiSession.Subscribe(namespace, dialect, query, onIndication, onError, options)` returning an
`MiSubscription` (counts: dropped, delivered, handler faults; `Completed`; `Leaked`) and `CimInstance.GetInstance(name)` for the embedded
`TargetInstance`. A clone needs `git submodule update --init` for it.

Written, **unverified on a host** (no Hyper-V and no administrator rights were available; only the pure mapping, the lifecycle over a fake
subscribe seam and the opt-in selection are unit-tested, in `tests/HyperWard.Core.Tests/WmiVmEventSourceTests.cs`).

- **Switch.** `HYPERWARD_VM_EVENTS=wmi` (case-insensitive) selects it. Unset or empty, or any other value (which also prints a warning), keeps
  polling. `Program.cs` reads it where the real backend is built; the fake backend never gets a source.
- **Layering.** `HyperWard.Wmi` cannot see the Broker's `IVmEventSource`, so it holds the parts that need only nativecim and `VmInfo`:
  `VmIndicationMapper` (indication snapshot to `VmIndication`) and `WmiVmEvents.Open` (session plus subscriptions). The adapter
  `WmiVmEventSource : IVmEventSource` is in `HyperWard.Broker`, which references both.
- **Queries.** Three, in `root/virtualization/v2`, dialect `WQL`: `SELECT * FROM __InstanceModificationEvent WITHIN 2 WHERE TargetInstance ISA
  'Msvm_ComputerSystem'`, and the same for `__InstanceCreationEvent` and `__InstanceDeletionEvent`. Three rather than one
  `__InstanceOperationEvent` because that is the conservative choice; whether one query would do was not tried.
- **`WITHIN 2` is polling.** For a WQL instance-event query the `WITHIN` clause is the interval at which WMI re-queries the class and diffs the
  result; it is not a push. A change is therefore seen up to about 2 s late, no better than our own poll of `ListVms`, unless the Hyper-V
  provider implements `Msvm_ComputerSystem` as a native event source. **That is not confirmed**: no Learn page read for this change says the
  class raises intrinsic events without `WITHIN`, and nothing was run. The gain of this source is therefore, at most, fewer full `ListVms`
  round trips (one cheap class re-query per interval instead of four queries and `GetSummaryInformation`); latency is not claimed better.
- **Mapping.** `Id` is `TargetInstance.Name`; the VM goes through `VmMapper.Map`, the decode path `ListVms` uses. Ignored (resync repairs it):
  a missing or non-`Msvm_ComputerSystem` `TargetInstance`, a `Name` that is not a GUID, the host's row (Caption `Hosting Computer System`; its
  Name is not a GUID either), a creation or modification with no `EnabledState` or `ElementName`, an unparsable value. A deletion becomes a
  `VmChange` with a null VM. An event carries no generation or memory, so a VM applied from an event has generation 0 and memory 0 in the hub's
  table until the next resync poll.
- **Callback discipline.** The mapper runs inside the callback on an immutable `CimInstance` snapshot; nothing native is kept. A throwing
  mapper drops the event.
- **Failure.** Any `onError` from a subscription (it ended with an error, or a handler fault) goes to the hub's failure callback, so the hub
  polls on its interval for good. Start failures (for example access denied) throw out of `Start` and the hub polls, as for any source.
- **Drops and ordering.** nativecim drops indications when its queue (1024) is full and counts them; the hub's periodic resync (30 s) repairs
  that. The three subscriptions deliver independently, so a deletion can be overtaken by a late modification of the same VM and the VM then
  reappears until the next resync; this is a known gap, bounded by the resync interval.
- **Stop.** `Stop` returns at once and disposes the subscriptions on another thread, because the hub calls it under its lock and disposing a
  subscription joins the thread running the handler, which may be waiting for that lock. Late callbacks from a stopped subscription are
  ignored by a generation check.

To verify on a host: run the broker elevated with `HYPERWARD_VM_EVENTS=wmi`, subscribe, start and stop a VM, and compare the event times with
a polling run; check the broker log for `event source failed`.
