"""The Python client's identification-level open of the broker's pipe (`hyperward.broker._open_pipe`).

kernel32 is replaced by a recorder, so these run on any Windows host and check the arguments CreateFileW receives and how a
failure is mapped to an error code, without a broker.
"""

from __future__ import annotations

import ctypes
import errno
import msvcrt
import os
from collections.abc import Callable
from typing import Any

import pytest

from hyperward import broker as broker_module
from hyperward.errors import ErrorCode, HyperWardError

INVALID = ctypes.c_void_p(-1).value
PIPE = "\\\\.\\pipe\\hyperward-test"
SQOS_PRESENT = 0x00100000
LEVEL_MASK = 0x00030000  # SECURITY_ANONYMOUS 0, IDENTIFICATION 0x10000, IMPERSONATION 0x20000, DELEGATION 0x30000
IDENTIFICATION = 0x00010000


class FakeFunction:
    """A kernel32 function: callable, and with the restype and argtypes attributes ctypes functions have."""

    restype: Any = None
    argtypes: Any = None

    def __init__(self, behaviour: Callable[..., Any]) -> None:
        self._behaviour = behaviour

    def __call__(self, *args: Any) -> Any:
        return self._behaviour(*args)


class FakeKernel32:
    def __init__(self, result: int | None) -> None:
        self.result = result
        self.calls: list[tuple[Any, ...]] = []
        self.closed: list[int] = []
        self.CreateFileW = FakeFunction(self._create)
        self.CloseHandle = FakeFunction(self.closed.append)

    def _create(self, *args: Any) -> int | None:
        self.calls.append(args)
        return self.result


@pytest.fixture
def kernel(monkeypatch: pytest.MonkeyPatch) -> Callable[..., FakeKernel32]:
    def install(result: int | None, last_error: int = 0) -> FakeKernel32:
        fake = FakeKernel32(result)
        monkeypatch.setattr(ctypes, "WinDLL", lambda *a, **k: fake, raising=False)
        monkeypatch.setattr(ctypes, "get_last_error", lambda: last_error)
        return fake

    return install


def test_the_pipe_is_opened_at_identification_level(
    kernel: Callable[..., FakeKernel32], monkeypatch: pytest.MonkeyPatch
) -> None:
    fake = kernel(1234)
    monkeypatch.setattr(msvcrt, "open_osfhandle", lambda handle, flags: 77)
    sentinel = object()
    monkeypatch.setattr(os, "fdopen", lambda fd, mode, buffering: sentinel)

    assert broker_module._open_pipe(PIPE) is sentinel

    (call,) = fake.calls
    path, access, share, security, disposition, flags, template = call
    assert path == PIPE
    assert access == 0x80000000 | 0x40000000  # GENERIC_READ | GENERIC_WRITE
    assert share == 0
    assert security is None
    assert disposition == 3  # OPEN_EXISTING
    # SQOS present with the identification level and no higher one: a server that squatted the name cannot impersonate this user.
    assert flags == SQOS_PRESENT | IDENTIFICATION
    assert flags & LEVEL_MASK == IDENTIFICATION
    assert template is None


def test_the_handle_is_closed_if_it_cannot_become_a_file(
    kernel: Callable[..., FakeKernel32], monkeypatch: pytest.MonkeyPatch
) -> None:
    fake = kernel(1234)

    def refuse(handle: int, flags: int) -> int:
        raise OSError(errno.EMFILE, "too many")

    monkeypatch.setattr(msvcrt, "open_osfhandle", refuse)
    with pytest.raises(OSError):
        broker_module._open_pipe(PIPE)
    assert fake.closed == [1234]


@pytest.mark.parametrize("failure", [INVALID, None])
def test_an_invalid_handle_raises_the_last_error(
    kernel: Callable[..., FakeKernel32], failure: int | None
) -> None:
    kernel(failure, last_error=5)
    with pytest.raises(PermissionError):
        broker_module._open_pipe(PIPE)


@pytest.mark.parametrize(
    ("last_error", "code", "text"),
    [
        (2, ErrorCode.DISCONNECTED, "no broker is listening"),
        (5, ErrorCode.ACCESS_DENIED, "does not allow this account"),
        (1, ErrorCode.DISCONNECTED, "cannot open"),
    ],
)
def test_a_failed_open_maps_to_the_documented_error_code(
    kernel: Callable[..., FakeKernel32], last_error: int, code: ErrorCode, text: str
) -> None:
    kernel(INVALID, last_error=last_error)
    with pytest.raises(HyperWardError) as caught:
        broker_module.PipeTransport("hyperward-test", timeout=0.0)
    assert caught.value.code is code
    assert text in str(caught.value)


def test_a_busy_pipe_is_retried_until_the_deadline_then_reported_as_disconnected(
    kernel: Callable[..., FakeKernel32],
) -> None:
    fake = kernel(INVALID, last_error=231)  # ERROR_PIPE_BUSY
    with pytest.raises(HyperWardError) as caught:
        broker_module.PipeTransport("hyperward-test", timeout=0.1)
    assert caught.value.code is ErrorCode.DISCONNECTED
    assert len(fake.calls) > 1
    assert all(call[5] & LEVEL_MASK == IDENTIFICATION for call in fake.calls)


def test_a_bare_name_is_opened_under_the_local_pipe_namespace(
    kernel: Callable[..., FakeKernel32],
) -> None:
    fake = kernel(INVALID, last_error=2)
    with pytest.raises(HyperWardError):
        broker_module.PipeTransport("hyperward-test", timeout=0.0)
    assert fake.calls[0][0] == PIPE
