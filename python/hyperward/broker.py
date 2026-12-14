"""A client for the broker, shaped like the native library so everything else works unchanged.

The broker (hyperward-broker) holds the Hyper-V rights and serves callers that hold none, over a
named pipe. With this client a process loads no DLL and needs no rights of its own: every call is a
request line to the broker, which checks the caller's policy (named in the broker's config, by the
caller's Windows identity) before it touches Hyper-V.

    lib = hyperward.broker.connect("hyperward-broker")
    hyperward.power.power("my-vm", "start", lib=lib)

Set HYPERWARD_BROKER_PIPE to the pipe name and the MCP server uses this client instead of the DLL
(see `from_environment`). The policy then comes from the broker's config, not from HYPERWARD_POLICY,
and cannot be narrowed from this side, so `policy.restrict` is refused.

The pipe carries one JSON object per line each way. Calls block, so a connection serves one call at
a time; a pool of connections lets guest reads wait while other calls go through.

A broker whose config puts a caller's operations behind an operator's approval answers a held request with
APPROVAL_REQUIRED, and the error's `approval_id` is the id the operator approves with (`hyperward-broker --approve <id>`);
repeating the identical call after that runs it once. The DLL has no approval step. A broker that
stops mid-call surfaces as DISCONNECTED, and the call is not repeated: it may have taken effect.

`BrokerLibrary.subscribe()` is the one operation that does not end after its reply: the broker answers once with a snapshot of
the VMs and then pushes an event line whenever one is added, removed, renamed or changes state. It runs on a connection of its
own, never a pooled one, so a long wait cannot hold up other calls:

    with lib.subscribe(read_timeout=30) as sub:
        for event in sub:
            print(event.name, event.state)

The state-changing calls take an optional `expect_state` (Running, Off, Saved, Paused or Transitioning): the broker refuses with
INVALID_STATE, changing nothing, unless the VM is in that state when it runs the call. The DLL has no such check.
"""

from __future__ import annotations

import base64
import errno
import functools
import inspect
import json
import os
import threading
import time
from collections.abc import Callable
from typing import Any, Protocol

from ._native import NativeLibrary
from .errors import ErrorCode, HyperWardError
from .models import VmEvent, VmInfo

PIPE_ENV = "HYPERWARD_BROKER_PIPE"
TIMEOUT_ENV = "HYPERWARD_BROKER_TIMEOUT"
DEFAULT_PIPE = "hyperward-broker"
_MAX_REPLY = 64 * 1024 * 1024
_WRITE_CHUNK = 32 * 1024
_ERROR_PIPE_BUSY = 231
_IDLE_POOL = 4
_STREAM_POLL_SECONDS = 0.02
_REPLY_POLL_SECONDS = 0.005

# The broker closes a connection that sits idle for five minutes, so a pooled one older than this is not used: a request sent on a
# connection the broker already closed fails with DISCONNECTED and is not retried, because it may have taken effect.
_MAX_IDLE_SECONDS = 240.0

_GENERIC_READ = 0x80000000
_GENERIC_WRITE = 0x40000000
_OPEN_EXISTING = 3
_SECURITY_SQOS_PRESENT = 0x00100000
_SECURITY_IDENTIFICATION = 0x00010000


def _reject_constant(name: str) -> Any:
    raise ValueError(f"{name} is not JSON")


def _parse_line(line: bytes) -> Any:
    """Parses one line the broker sent. Anything that is not JSON, however it fails, is a HyperWardError.

    The text of the line is never put in the error: it comes from outside the process. Nesting deep enough to overflow
    the parser (RecursionError), an integer too long to convert, NaN and Infinity, and bytes that are not UTF-8 are all
    "not JSON" here.
    """
    try:
        return json.loads(line, parse_constant=_reject_constant)
    except (ValueError, RecursionError):
        raise HyperWardError(
            ErrorCode.INTERNAL, "the broker sent a line that is not JSON"
        ) from None


def _open_pipe(path: str) -> Any:
    """Opens the broker's pipe so the server can identify this process but cannot impersonate it.

    The C runtime's open() asks for impersonation level, which would let a process that made the pipe first (before the
    service started) act as this user. Identification is all the broker needs.
    """
    import ctypes
    import msvcrt
    from ctypes import wintypes

    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.CreateFileW.restype = wintypes.HANDLE
    kernel32.CreateFileW.argtypes = [
        wintypes.LPCWSTR,
        wintypes.DWORD,
        wintypes.DWORD,
        wintypes.LPVOID,
        wintypes.DWORD,
        wintypes.DWORD,
        wintypes.HANDLE,
    ]
    handle = kernel32.CreateFileW(
        path,
        _GENERIC_READ | _GENERIC_WRITE,
        0,
        None,
        _OPEN_EXISTING,
        _SECURITY_SQOS_PRESENT | _SECURITY_IDENTIFICATION,
        None,
    )
    if handle is None or handle == ctypes.c_void_p(-1).value:
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        fd = msvcrt.open_osfhandle(handle, os.O_RDWR | os.O_BINARY)
    except OSError:
        kernel32.CloseHandle(handle)
        raise
    return os.fdopen(fd, "r+b", buffering=0)


class BrokerTimeout(HyperWardError):
    """The broker did not finish a reply within the client's read timeout (code TIMEOUT).

    A subclass so `guest_read` can tell it from the broker's own TIMEOUT reply (which means "no event yet" there). The
    connection it happened on is closed and never reused: the reply may still arrive, and would answer the wrong call.
    """


class Transport(Protocol):
    """One connection to the broker: send a request object, get the reply object."""

    def call(self, request: dict[str, Any]) -> dict[str, Any]: ...

    def close(self) -> None: ...


class PipeTransport:
    """A connection to the broker's named pipe on this machine."""

    def __init__(
        self, name: str, timeout: float = 3.0, read_timeout: float | None = None
    ) -> None:
        """`timeout` is how long to wait for the pipe to accept the connection. `read_timeout` (seconds, None: no limit)
        bounds the wait for each call's reply, measured from when the request was sent."""
        self.read_timeout = read_timeout
        self._closed = False
        path = name if name.startswith("\\\\") else "\\\\.\\pipe\\" + name
        deadline = time.monotonic() + timeout
        while True:
            try:
                self._file = _open_pipe(path)
                break
            except FileNotFoundError:
                raise HyperWardError(
                    ErrorCode.DISCONNECTED, f"no broker is listening on {path}"
                ) from None
            except PermissionError:
                raise HyperWardError(
                    ErrorCode.ACCESS_DENIED,
                    f"the broker's pipe {path} does not allow this account",
                ) from None
            except OSError as exc:
                # All server instances are momentarily busy: the broker makes the next one right after a connect.
                # The C runtime's open() reports ERROR_PIPE_BUSY as EINVAL, without a winerror.
                busy = (
                    getattr(exc, "winerror", None) == _ERROR_PIPE_BUSY
                    or exc.errno == errno.EINVAL
                )
                if busy and time.monotonic() < deadline:
                    time.sleep(0.02)
                    continue
                raise HyperWardError(
                    ErrorCode.DISCONNECTED, f"cannot open {path}: {exc}"
                ) from None
        self._buffer = b""

    def _read_reply_line(self, wait: float) -> None:
        """Fills the buffer up to a newline, polling the pipe so a stalled broker cannot block past the read timeout."""
        assert self.read_timeout is not None
        deadline = time.monotonic() + self.read_timeout + wait
        while b"\n" not in self._buffer:
            try:
                waiting = self._available()
            except EOFError:
                raise HyperWardError(
                    ErrorCode.DISCONNECTED, "the broker closed the connection"
                ) from None
            if waiting:
                chunk = self._file.read(min(waiting, 65536))
                if not chunk:
                    raise HyperWardError(
                        ErrorCode.DISCONNECTED, "the broker closed the connection"
                    )
                self._buffer += chunk
                if len(self._buffer) > _MAX_REPLY:
                    raise HyperWardError(
                        ErrorCode.DISCONNECTED, "the broker's reply is too long"
                    )
            elif time.monotonic() >= deadline:
                self._discard()
                raise BrokerTimeout(
                    ErrorCode.TIMEOUT,
                    f"the broker did not finish its reply within {self.read_timeout + wait:g} seconds; "
                    "the connection was closed",
                )
            else:
                time.sleep(_REPLY_POLL_SECONDS)

    def _discard(self) -> None:
        """Closes the connection and drops buffered bytes, so nothing of a late reply can be read as the next call's."""
        self._buffer = b""
        self.close()

    def call(self, request: dict[str, Any], wait: float = 0.0) -> dict[str, Any]:
        """Sends `request` and returns the reply. `wait` is extra seconds the broker is *asked* to hold the reply
        (guest_read's timeout_ms); it is added to the read timeout, which then applies to the broker's silence beyond it.
        """
        if self._closed:
            raise HyperWardError(ErrorCode.DISCONNECTED, "the connection is closed")
        data = json.dumps(request, separators=(",", ":")).encode("utf-8") + b"\n"
        try:
            view = memoryview(data)
            while view:
                view = view[self._file.write(view) :]
            if self.read_timeout is not None:
                self._read_reply_line(wait)
            while b"\n" not in self._buffer:
                chunk = self._file.read(65536)
                if not chunk:
                    raise HyperWardError(
                        ErrorCode.DISCONNECTED, "the broker closed the connection"
                    )
                self._buffer += chunk
                if len(self._buffer) > _MAX_REPLY:
                    raise HyperWardError(
                        ErrorCode.DISCONNECTED, "the broker's reply is too long"
                    )
        except OSError as exc:
            raise HyperWardError(
                ErrorCode.DISCONNECTED, f"the broker connection failed: {exc}"
            ) from None
        line, _, self._buffer = self._buffer.partition(b"\n")
        reply = _parse_line(line)
        if not isinstance(reply, dict):
            raise HyperWardError(
                ErrorCode.INTERNAL, "the broker sent something other than an object"
            )
        return reply

    def close(self) -> None:
        self._closed = True
        self._file.close()

    # Streaming. A subscription reads without having sent anything, and must be able to stop waiting, so it polls the pipe
    # for available bytes instead of blocking in a read that nothing could interrupt.

    def _available(self) -> int:
        """How many bytes are waiting to be read. A closed or broken pipe is the end of the stream (EOFError)."""
        import ctypes
        import msvcrt
        from ctypes import wintypes

        kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel32.PeekNamedPipe.argtypes = [
            wintypes.HANDLE,
            wintypes.LPVOID,
            wintypes.DWORD,
            wintypes.LPVOID,
            ctypes.POINTER(wintypes.DWORD),
            wintypes.LPVOID,
        ]
        kernel32.PeekNamedPipe.restype = wintypes.BOOL
        try:
            handle = msvcrt.get_osfhandle(self._file.fileno())
        except (OSError, ValueError):
            raise EOFError from None
        count = wintypes.DWORD(0)
        if not kernel32.PeekNamedPipe(handle, None, 0, None, ctypes.byref(count), None):
            raise EOFError
        return int(count.value)

    def read_line(self, timeout: float | None, stop: threading.Event) -> bytes | None:
        """The next line the broker pushed (without its newline), or None if `timeout` seconds pass first.

        Raises EOFError when the broker closed the connection or `stop` is set.
        """
        deadline = None if timeout is None else time.monotonic() + timeout
        while True:
            if b"\n" in self._buffer:
                line, _, self._buffer = self._buffer.partition(b"\n")
                return line
            if stop.is_set() or len(self._buffer) > _MAX_REPLY:
                raise EOFError
            waiting = self._available()
            if waiting:
                try:
                    chunk = self._file.read(min(waiting, 65536))
                except OSError:
                    raise EOFError from None
                if not chunk:
                    raise EOFError
                self._buffer += chunk
                continue
            if deadline is not None and time.monotonic() >= deadline:
                return None
            time.sleep(_STREAM_POLL_SECONDS)

    def send(self, request: dict[str, Any]) -> None:
        """Writes one request line and does not wait for anything."""
        data = json.dumps(request, separators=(",", ":")).encode("utf-8") + b"\n"
        try:
            view = memoryview(data)
            while view:
                view = view[self._file.write(view) :]
        except OSError as exc:
            raise HyperWardError(
                ErrorCode.DISCONNECTED, f"the broker connection failed: {exc}"
            ) from None


class Subscription:
    """The broker's pushed VM events on a connection of its own. Made by `BrokerLibrary.subscribe`.

    `snapshot` is every VM the caller may see (the broker cuts it to the caller's VM scope) and `poll_ms` is how often the broker
    looks; the events that follow are relative to exactly that snapshot. Read them with `get(timeout)`, or iterate (the loop ends
    when the subscription does). It ends, quietly, when the broker says "closed" (`end_reason` is its reason: overflow, stalled
    or shutdown), when the connection drops (`end_reason` is "disconnected") or when `close()` is called, from any thread
    (`end_reason` is "stopped"). There is no resume: after an end, subscribe again for a fresh snapshot.

    The text in events (VM names) comes from the host and is untrusted, like every name; the MCP tools clean it.
    """

    def __init__(
        self,
        transport: Any,
        snapshot: list[VmInfo],
        poll_ms: int,
        queue: int,
        read_timeout: float | None,
    ) -> None:
        self._transport = transport
        self._read_timeout = read_timeout
        self._stop = threading.Event()
        self._io = threading.Lock()
        self.snapshot = snapshot
        self.poll_ms = poll_ms
        self.queue = queue
        self.end_reason: str | None = None

    @property
    def ended(self) -> bool:
        return self.end_reason is not None

    def get(self, timeout: float | None = None) -> VmEvent | None:
        """The next event, or None if none arrived within `timeout` seconds (None waits without limit) or the subscription ended.

        Check `ended` to tell the two apart. A line that is a refusal, not an event, raises HyperWardError and ends it.
        """
        deadline = None if timeout is None else time.monotonic() + timeout
        with self._io:
            while self.end_reason is None:
                remaining = (
                    None if deadline is None else max(0.0, deadline - time.monotonic())
                )
                try:
                    line = self._transport.read_line(remaining, self._stop)
                except EOFError:
                    self._end("stopped" if self._stop.is_set() else "disconnected")
                    break
                if line is None:
                    return None
                try:
                    message = _parse_line(line)
                except HyperWardError:
                    self._end("disconnected")
                    raise
                if not isinstance(message, dict):
                    continue
                if message.get("ok") is False:
                    self._end("refused")
                    raise _reply_error(message)
                kind = message.get("event")
                if kind == "closed":
                    self._end(str(message.get("reason", "closed")))
                    break
                if kind == "vm":
                    try:
                        return VmEvent.from_json(message)
                    except (KeyError, ValueError, TypeError):
                        continue  # an event this client cannot read is not worth ending for
                # any other line is from a newer broker; skip it
        return None

    def _end(self, reason: str) -> None:
        if self.end_reason is None:
            self.end_reason = reason
        self._transport.close()

    def close(self) -> None:
        """Stops the subscription and closes its connection. Safe from another thread, and safe to call twice."""
        self._stop.set()
        with (
            self._io
        ):  # a reader in get() notices the stop within a few milliseconds and lets go
            if self.end_reason is None:
                self.end_reason = "stopped"
                self._transport.close()

    def __enter__(self) -> Subscription:
        return self

    def __exit__(self, *exc: object) -> None:
        self.close()

    def __iter__(self) -> Subscription:
        return self

    def __next__(self) -> VmEvent:
        event = self.get(self._read_timeout)
        if event is not None:
            return event
        if self.ended:
            raise StopIteration
        raise HyperWardError(
            ErrorCode.TIMEOUT,
            f"no VM event arrived within {self._read_timeout:g} seconds",
        )


def _unreadable() -> HyperWardError:
    """The error for a reply that is JSON but not the shape this client was told to expect. Nothing of the reply is quoted."""
    return HyperWardError(
        ErrorCode.INTERNAL, "the broker sent a reply this client cannot read"
    )


def _reply_error(reply: dict[str, Any]) -> HyperWardError:
    """The HyperWardError for a broker reply that says ok:false."""
    raw = reply.get("code", ErrorCode.INTERNAL)
    # Only a JSON integer is a code. Anything else (a string, a list, null, a boolean) is a broker this client does not understand.
    code = (
        ErrorCode.from_value(raw)
        if isinstance(raw, int) and not isinstance(raw, bool)
        else ErrorCode.INTERNAL
    )
    approval_id = (
        reply.get("approval_id") if code is ErrorCode.APPROVAL_REQUIRED else None
    )
    return HyperWardError(
        code,
        str(reply.get("error", "")),
        approval_id if isinstance(approval_id, str) else None,
    )


class BrokerLibrary(NativeLibrary):
    """Everything NativeLibrary offers, answered by the broker. Guest sessions are the broker's, named by the same handles."""

    # The broker reports no job progress and cannot cancel a job, so there is nothing to watch.
    watching = None  # type: ignore[assignment]

    def __init__(self, connect: Callable[[], Transport]) -> None:  # noqa: D107 - deliberately not calling super().__init__
        self._connect = connect
        self._idle: list[tuple[Transport, float]] = []
        self._lock = threading.Lock()

    def close(self) -> None:
        """Closes the idle connections. Guest sessions are not closed; the broker expires them."""
        with self._lock:
            idle, self._idle = self._idle, []
        for transport, _ in idle:
            transport.close()

    def _request(
        self,
        op: str,
        _keep_null: tuple[str, ...] = (),
        _wait: float = 0.0,
        **fields: Any,
    ) -> Any:
        """Sends one request on a connection of its own for the call's duration and returns the result.

        A field whose value is None is left out, except the ones named in `_keep_null`, which are sent as JSON null.
        """
        request: dict[str, Any] = {"op": op}
        request.update(
            {k: v for k, v in fields.items() if v is not None or k in _keep_null}
        )
        transport = None
        stale: list[Transport] = []
        with self._lock:
            now = time.monotonic()
            while self._idle:
                candidate, since = self._idle.pop()
                if now - since > _MAX_IDLE_SECONDS:
                    stale.append(candidate)
                    continue
                transport = candidate
                break
        for old in stale:
            old.close()
        if transport is None:
            transport = self._connect()
        try:
            if _wait and getattr(transport, "read_timeout", None) is not None:
                reply = transport.call(request, wait=_wait)  # type: ignore[call-arg]
            else:
                reply = transport.call(request)
        except BaseException:
            transport.close()
            raise
        with self._lock:
            keep = len(self._idle) < _IDLE_POOL
            if keep:
                self._idle.append((transport, time.monotonic()))
        if not keep:
            transport.close()
        if reply.get("ok") is True:
            return reply.get("result")
        raise _reply_error(reply)

    def subscribe(
        self, *, read_timeout: float | None = None, open_timeout: float = 10.0
    ) -> Subscription:
        """Opens a subscription to VM changes on a connection of its own (not a pooled one) and returns it.

        Needs the read tier. The broker answers with a snapshot, which is `.snapshot`, and then pushes events (see `Subscription`).
        `read_timeout` is how long iterating waits for the next event before raising TIMEOUT (None: without limit); `get(timeout)` takes
        its own. A caller that is over the broker's subscription cap, or lacks the read tier, gets the broker's refusal here.
        """
        transport = self._connect()
        try:
            if not (hasattr(transport, "send") and hasattr(transport, "read_line")):
                raise HyperWardError(
                    ErrorCode.NOT_IMPLEMENTED,
                    "this connection cannot carry a streaming operation",
                )
            transport.send({"op": "subscribe"})
            line = transport.read_line(open_timeout, threading.Event())
            if line is None:
                raise HyperWardError(
                    ErrorCode.TIMEOUT, "the broker did not answer subscribe"
                )
            reply = _parse_line(line)
            if not isinstance(reply, dict):
                raise HyperWardError(
                    ErrorCode.INTERNAL, "the broker sent something other than an object"
                )
            if reply.get("ok") is not True:
                raise _reply_error(reply)
            try:
                result = reply.get("result") or {}
                snapshot = [VmInfo.from_json(item) for item in result.get("vms", [])]
                poll_ms = int(result.get("poll_ms", 0))
                queue = int(result.get("queue", 0))
            except (KeyError, ValueError, TypeError, AttributeError):
                raise _unreadable() from None
            return Subscription(transport, snapshot, poll_ms, queue, read_timeout)
        except EOFError:
            transport.close()
            raise HyperWardError(
                ErrorCode.DISCONNECTED, "the broker closed the connection"
            ) from None
        except BaseException:
            transport.close()
            raise

    def list_vms(self) -> list[VmInfo]:
        try:
            return [VmInfo.from_json(item) for item in self._request("list_vms")]
        except (KeyError, ValueError, TypeError, AttributeError):
            raise _unreadable() from None

    def policy_get(self) -> str:
        who = self.whoami()
        carried = (
            "limits",
            "paths",
            "export_paths",
            "copy_paths",
            "switches",
            "trust_existing_disks",
            "approval_ops",
            "caller",
            "server",
            "matched",
            "vhd_inspector",
            "iso_inspector",
            "broker_version",
            "protocol_version",
        )
        if not isinstance(who.get("tiers"), list):
            raise _unreadable()
        return json.dumps(
            {"tiers": who["tiers"], "vms": who.get("vms")}
            | {k: who[k] for k in carried if k in who}
        )

    def whoami(self) -> dict[str, Any]:
        """The caller's whole policy as the broker reports it: tiers, VM scope, limits, path roots, switch policy and more."""
        return self._request("whoami")  # type: ignore[no-any-return]

    def capabilities(self) -> dict[str, Any]:
        """Every broker operation with its tier, whether it names a VM, and its status (verified, written, not_implemented)."""
        return self._request("capabilities")  # type: ignore[no-any-return]

    def audit_tail(
        self, limit: int | None = None, before: int | None = None
    ) -> dict[str, Any]:
        """This caller's own audit records, newest first. `before` is a `next_before` from an earlier reply."""
        return self._request("audit_tail", limit=limit, before=before)  # type: ignore[no-any-return]

    def policy_restrict(self, request: dict[str, list[str]]) -> str:
        raise HyperWardError(
            ErrorCode.POLICY_DENIED,
            "the policy belongs to the broker's configuration and cannot be narrowed from here",
        )

    def checkpoint_list(self, vm_id: str) -> list[dict[str, Any]]:
        return self._request("list_checkpoints", vm=vm_id)  # type: ignore[no-any-return]

    def checkpoint_create(
        self, vm_id: str, name: str | None, expect_state: str | None = None
    ) -> dict[str, Any]:
        return self._request(
            "create_checkpoint", vm=vm_id, name=name, expect_state=expect_state
        )  # type: ignore[no-any-return]

    def checkpoint_apply(
        self, vm_id: str, checkpoint_id: str, expect_state: str | None = None
    ) -> None:
        self._request(
            "apply_checkpoint",
            vm=vm_id,
            checkpoint=checkpoint_id,
            expect_state=expect_state,
        )

    def checkpoint_delete(
        self, vm_id: str, checkpoint_id: str, expect_state: str | None = None
    ) -> None:
        self._request(
            "delete_checkpoint",
            vm=vm_id,
            checkpoint=checkpoint_id,
            expect_state=expect_state,
        )

    def vm_create(self, request: dict[str, Any]) -> dict[str, Any]:
        return self._request("create_vm", request=request)  # type: ignore[no-any-return]

    def vm_get(self, vm_id: str) -> dict[str, Any]:
        return self._request("get_vm_settings", vm=vm_id)  # type: ignore[no-any-return]

    def vm_dvd_drives(self, vm_id: str) -> list[dict[str, Any]]:
        return self._request("list_vm_dvd_drives", vm=vm_id)  # type: ignore[no-any-return]

    def vm_dvd_add(
        self, vm_id: str, request: dict[str, Any], expect_state: str | None = None
    ) -> dict[str, Any]:
        result: dict[str, Any] = self._request(
            "add_vm_dvd_drive", vm=vm_id, request=request, expect_state=expect_state
        )
        return result

    def vm_dvd_insert(
        self,
        vm_id: str,
        drive_id: str,
        request: dict[str, Any],
        expect_state: str | None = None,
    ) -> dict[str, Any]:
        result: dict[str, Any] = self._request(
            "insert_vm_dvd",
            vm=vm_id,
            drive=drive_id,
            request=request,
            expect_state=expect_state,
        )
        return result

    def vm_dvd_eject(
        self, vm_id: str, drive_id: str, expect_state: str | None = None
    ) -> None:
        self._request(
            "eject_vm_dvd", vm=vm_id, drive=drive_id, expect_state=expect_state
        )

    def vm_dvd_remove(
        self, vm_id: str, drive_id: str, expect_state: str | None = None
    ) -> None:
        self._request(
            "remove_vm_dvd_drive", vm=vm_id, drive=drive_id, expect_state=expect_state
        )

    def vhd_create(self, request: dict[str, Any]) -> dict[str, Any]:
        return self._request("create_vhd", request=request)  # type: ignore[no-any-return]

    def vm_disks(self, vm_id: str) -> list[dict[str, Any]]:
        return self._request("list_vm_disks", vm=vm_id)  # type: ignore[no-any-return]

    def vm_disk_attach(
        self, vm_id: str, request: dict[str, Any], expect_state: str | None = None
    ) -> dict[str, Any]:
        return self._request(
            "attach_vm_disk", vm=vm_id, request=request, expect_state=expect_state
        )  # type: ignore[no-any-return]

    def vm_disk_detach(
        self, vm_id: str, disk_id: str, expect_state: str | None = None
    ) -> None:
        self._request(
            "detach_vm_disk", vm=vm_id, disk=disk_id, expect_state=expect_state
        )

    def vswitch_list(self) -> list[dict[str, Any]]:
        return self._request("list_vswitches")  # type: ignore[no-any-return]

    def vswitch_create(self, request: dict[str, Any]) -> dict[str, Any]:
        return self._request("create_vswitch", request=request)  # type: ignore[no-any-return]

    def vswitch_delete(self, switch_id: str) -> None:
        self._request("delete_vswitch", switch=switch_id)

    def vm_nics(self, vm_id: str) -> list[dict[str, Any]]:
        return self._request("list_vm_nics", vm=vm_id)  # type: ignore[no-any-return]

    def vm_thumbnail(self, vm_id: str, width: int, height: int) -> dict[str, Any]:
        # 0 means the default size; the broker's request leaves the field out.
        return self._request(
            "get_thumbnail", vm=vm_id, width=width or None, height=height or None
        )  # type: ignore[no-any-return]

    def vm_guest_info(self, vm_id: str) -> dict[str, Any]:
        return self._request("get_guest_info", vm=vm_id)  # type: ignore[no-any-return]

    def vm_copy_file_to_guest(
        self, vm_id: str, request: dict[str, Any]
    ) -> dict[str, Any]:
        return self._request("copy_file_to_guest", vm=vm_id, request=request)  # type: ignore[no-any-return]

    def vm_screen_size(self, vm_id: str) -> dict[str, Any]:
        return self._request("get_screen_size", vm=vm_id)  # type: ignore[no-any-return]

    def vm_type_text(self, vm_id: str, text: str) -> None:
        self._request("type_text", vm=vm_id, text=text)

    def vm_press_keys(self, vm_id: str, keys: list[str]) -> None:
        self._request("press_keys", vm=vm_id, keys=keys)

    def vm_ctrl_alt_del(self, vm_id: str) -> None:
        self._request("press_ctrl_alt_del", vm=vm_id)

    def vm_type_scancodes(self, vm_id: str, scancodes: bytes) -> None:
        self._request("type_scancodes", vm=vm_id, scancodes=list(scancodes))

    def vm_mouse_move(self, vm_id: str, x: int, y: int) -> dict[str, Any]:
        return self._request("move_mouse", vm=vm_id, x=x, y=y)  # type: ignore[no-any-return]

    def vm_mouse_click(self, vm_id: str, button: int) -> None:
        self._request("click_mouse", vm=vm_id, button=button)

    def vm_mouse_scroll(self, vm_id: str, delta: int) -> None:
        self._request("scroll_mouse", vm=vm_id, delta=delta)

    def vm_nic_add(
        self, vm_id: str, request: dict[str, Any], expect_state: str | None = None
    ) -> dict[str, Any]:
        return self._request(
            "add_vm_nic", vm=vm_id, request=request, expect_state=expect_state
        )  # type: ignore[no-any-return]

    def vm_nic_connect(
        self,
        vm_id: str,
        nic_id: str,
        switch_id: str | None,
        expect_state: str | None = None,
    ) -> None:
        # The broker needs "switch" present: an explicit null disconnects, and a missing field is refused.
        self._request(
            "connect_vm_nic",
            _keep_null=("switch",),
            vm=vm_id,
            nic=nic_id,
            switch=switch_id,
            expect_state=expect_state,
        )

    def vm_nic_remove(
        self, vm_id: str, nic_id: str, expect_state: str | None = None
    ) -> None:
        self._request("remove_vm_nic", vm=vm_id, nic=nic_id, expect_state=expect_state)

    def vm_modify(
        self, vm_id: str, patch: dict[str, Any], expect_state: str | None = None
    ) -> dict[str, Any]:
        return self._request(
            "modify_vm", vm=vm_id, request=patch, expect_state=expect_state
        )  # type: ignore[no-any-return]

    def vm_export(
        self, vm_id: str, request: dict[str, Any], expect_state: str | None = None
    ) -> dict[str, Any]:
        return self._request(
            "export_vm", vm=vm_id, request=request, expect_state=expect_state
        )  # type: ignore[no-any-return]

    def vm_import(self, request: dict[str, Any]) -> dict[str, Any]:
        return self._request("import_vm", request=request)  # type: ignore[no-any-return]

    def vm_delete(
        self, vm_id: str, confirm_name: str, expect_state: str | None = None
    ) -> None:
        self._request(
            "delete_vm", vm=vm_id, name=confirm_name, expect_state=expect_state
        )

    def host_get(self) -> dict[str, Any]:
        return self._request("get_host_settings")  # type: ignore[no-any-return]

    def host_set(self, patch: dict[str, Any]) -> dict[str, Any]:
        return self._request("set_host_settings", request=patch)  # type: ignore[no-any-return]

    def vm_power(
        self, vm_id: str, action: str, expect_state: str | None = None
    ) -> None:
        self._request("vm_power", vm=vm_id, action=action, expect_state=expect_state)

    # Guest sessions. The broker holds them, owned by this account, and closes one nobody touches for a while.

    def guest_open(self, vm_id: str, timeout_ms: int) -> int:
        reply = self._request("guest_open", vm=vm_id, timeout_ms=timeout_ms)
        return _handle(reply, "session")

    def guest_hello(self, session: int) -> dict[str, Any]:
        return self._request("guest_hello", session=session)  # type: ignore[no-any-return]

    def guest_start(self, session: int, request: dict[str, Any]) -> int:
        reply = self._request("guest_start", session=session, request=request)
        return _handle(reply, "channel")

    def guest_read(
        self, session: int, channel: int, timeout_ms: int
    ) -> dict[str, Any] | None:
        """The next event, or None if nothing arrived within the timeout."""
        try:
            return self._request(
                "guest_read",
                _wait=max(0, timeout_ms) / 1000.0,
                session=session,
                channel=channel,
                timeout_ms=timeout_ms,
            )  # type: ignore[no-any-return]
        except BrokerTimeout:
            raise  # the broker went silent; that is not "no event yet"
        except HyperWardError as exc:
            if exc.code is ErrorCode.TIMEOUT:
                return None
            raise

    def guest_write(self, session: int, channel: int, data: bytes) -> None:
        if not data:
            self._request("guest_write", session=session, channel=channel)
            return
        for offset in range(0, len(data), _WRITE_CHUNK):
            chunk = base64.b64encode(data[offset : offset + _WRITE_CHUNK]).decode(
                "ascii"
            )
            self._request("guest_write", session=session, channel=channel, data=chunk)

    def guest_resize(self, session: int, channel: int, cols: int, rows: int) -> None:
        self._request(
            "guest_resize", session=session, channel=channel, cols=cols, rows=rows
        )

    def guest_kill(self, session: int, channel: int) -> None:
        self._request("guest_kill", session=session, channel=channel)

    def guest_close(self, session: int) -> None:
        self._request("guest_close", session=session)


def _handle(reply: Any, key: str) -> int:
    """The integer handle `key` of a reply, or the unreadable-reply error."""
    value = reply.get(key) if isinstance(reply, dict) else None
    if not isinstance(value, int) or isinstance(value, bool):
        raise _unreadable()
    return value


def _checked_shape(
    fn: Callable[..., Any], shape: type, nullable: bool
) -> Callable[..., Any]:
    @functools.wraps(fn)
    def wrapper(*args: Any, **kwargs: Any) -> Any:
        result = fn(*args, **kwargs)
        if isinstance(result, shape) or (nullable and result is None):
            return result
        raise _unreadable()

    return wrapper


def _guard_reply_shapes() -> None:
    """Makes every BrokerLibrary method that is annotated to return a dict or a list refuse a reply of another shape.

    The higher layers index into what these return, so a broker that answers with a string or a number where an object or a
    list belongs would otherwise surface as a TypeError or a KeyError far from the cause.
    """
    for name, fn in list(vars(BrokerLibrary).items()):
        if name.startswith("_") or not inspect.isfunction(fn):
            continue
        returns = str(fn.__annotations__.get("return", ""))
        nullable = returns.endswith("| None")
        base = returns.removesuffix(" | None")
        if base.startswith("dict["):
            setattr(BrokerLibrary, name, _checked_shape(fn, dict, nullable))
        elif base.startswith("list["):
            setattr(BrokerLibrary, name, _checked_shape(fn, list, nullable))


_guard_reply_shapes()


def connect(
    pipe: str = DEFAULT_PIPE,
    *,
    timeout: float = 3.0,
    read_timeout: float | None = None,
) -> BrokerLibrary:
    """A library backed by the broker on the named pipe. Connects lazily, on the first call.

    `timeout` is the connect wait. `read_timeout` (seconds; None, the default, waits without limit) bounds how long a call
    waits for the broker's reply; on expiry the call raises TIMEOUT and its connection is discarded. `guest_read` adds its own
    `timeout_ms` to that, and subscriptions are not bounded by it.
    """
    if read_timeout is not None and not read_timeout > 0:
        raise HyperWardError(
            ErrorCode.INVALID_ARGUMENT, "read_timeout must be positive"
        )
    return BrokerLibrary(lambda: PipeTransport(pipe, timeout, read_timeout))


def from_environment() -> BrokerLibrary | None:
    """The broker library if HYPERWARD_BROKER_PIPE is set (a pipe name), else None (use the DLL)."""
    name = os.environ.get(PIPE_ENV, "").strip()
    if not name:
        return None
    raw = os.environ.get(TIMEOUT_ENV, "").strip()
    read_timeout: float | None = None
    if raw:
        try:
            read_timeout = float(raw)
        except ValueError:
            read_timeout = None
        if read_timeout is None or not 0 < read_timeout < float("inf"):
            raise HyperWardError(
                ErrorCode.INVALID_ARGUMENT,
                f"{TIMEOUT_ENV} must be a positive number of seconds",
            )
    return connect(name, read_timeout=read_timeout)
