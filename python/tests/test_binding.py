"""Tests for the ctypes binding.

Unit tests use a fake export table, so they run anywhere. The integration test runs
against the real NativeAOT DLL when HYPERWARD_NATIVE_DLL points at it.
"""

from __future__ import annotations

import ctypes
import json
import os
import subprocess
import sys
import uuid

import pytest

from hyperward._native import ABI_VERSION
from hyperward import ErrorCode, HyperWardError, NativeLibrary, VmState

SAMPLE = [
    {
        "id": "00000000-0000-0000-0000-000000000001",
        "name": "fake-vm",
        "state": "Running",
        "generation": 2,
        "memory_assigned_mb": 2048,
        "uptime_seconds": 60,
    }
]


class FakeExports:
    """Mimics the DLL: writes UTF-8 buffers through out pointers and records frees."""

    def __init__(
        self,
        payload: str = "[]",
        code: int = 0,
        error: str = "",
        abi: int = ABI_VERSION,
    ) -> None:
        self.payload = payload
        self.code = code
        self.error = error
        self.abi = abi
        self.allocated: list[int] = []
        self.freed: list[int] = []
        self._buffers: list[ctypes.Array[ctypes.c_char]] = []

    def _emit(self, out: object, text: str) -> int:
        buf = ctypes.create_string_buffer(text.encode("utf-8"))
        self._buffers.append(buf)
        address = ctypes.addressof(buf)
        out._obj.value = address  # type: ignore[attr-defined]
        self.allocated.append(address)
        return 0

    def hw_abi_version(self) -> int:
        return self.abi

    def hw_list_vms(self, out: object) -> int:
        if self.code:
            return self.code
        return self._emit(out, self.payload)

    def hw_last_error_message(self, out: object) -> int:
        return self._emit(out, self.error)

    def hw_free(self, p: ctypes.c_void_p) -> None:
        self.freed.append(p.value)  # type: ignore[arg-type]


def test_list_vms_parses_typed_models_and_frees_buffer() -> None:
    fake = FakeExports(payload=json.dumps(SAMPLE))
    vms = NativeLibrary(fake).list_vms()

    assert len(vms) == 1
    vm = vms[0]
    assert vm.id == uuid.UUID("00000000-0000-0000-0000-000000000001")
    assert vm.state is VmState.RUNNING
    assert vm.memory_assigned_mb == 2048
    assert fake.freed == fake.allocated


def test_error_code_and_message_become_exception() -> None:
    fake = FakeExports(code=int(ErrorCode.NOT_IMPLEMENTED), error="not built yet")
    with pytest.raises(HyperWardError) as info:
        NativeLibrary(fake).list_vms()

    assert info.value.code is ErrorCode.NOT_IMPLEMENTED
    assert info.value.message == "not built yet"
    assert fake.freed == fake.allocated


def test_unknown_state_maps_to_unknown() -> None:
    item = dict(SAMPLE[0], state="SomethingNew")
    vm = NativeLibrary(FakeExports(payload=json.dumps([item]))).list_vms()[0]
    assert vm.state is VmState.UNKNOWN


def test_abi_mismatch_is_rejected() -> None:
    with pytest.raises(HyperWardError) as info:
        NativeLibrary(FakeExports(abi=1))
    assert info.value.code is ErrorCode.INTERNAL


@pytest.mark.skipif(
    not os.environ.get("HYPERWARD_NATIVE_DLL"),
    reason="set HYPERWARD_NATIVE_DLL to the built DLL",
)
def test_real_dll_with_fake_backend() -> None:
    # Run in a child process so the backend environment variable is read on first load.
    code = (
        "import hyperward; vms = hyperward.list_vms(); "
        "assert [v.name for v in vms] == ['fake-vm'], vms; print('ok')"
    )
    env = dict(
        os.environ,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_TEST_HOOKS="1",
        HYPERWARD_ALLOW_UNSAFE_DLL="1",
    )
    result = subprocess.run(
        [sys.executable, "-c", code],
        env=env,
        capture_output=True,
        text=True,
        check=False,
    )
    assert result.returncode == 0, result.stderr
    assert result.stdout.strip() == "ok"


@pytest.mark.skipif(
    not os.environ.get("HYPERWARD_NATIVE_DLL"),
    reason="set HYPERWARD_NATIVE_DLL to the built DLL",
)
def test_real_dll_wmi_backend_lists_or_denies() -> None:
    # Read-only. With Hyper-V rights this lists VMs; without them it must be ACCESS_DENIED,
    # never an empty list that looks like "no VMs".
    code = (
        "import hyperward\n"
        "try:\n"
        "    vms = hyperward.list_vms()\n"
        "    print('ok', len(vms))\n"
        "except hyperward.HyperWardError as e:\n"
        "    print(e.code.name)\n"
    )
    env = {k: v for k, v in os.environ.items() if k != "HYPERWARD_BACKEND"}
    env["HYPERWARD_ALLOW_UNSAFE_DLL"] = "1"
    result = subprocess.run(
        [sys.executable, "-c", code],
        env=env,
        capture_output=True,
        text=True,
        check=False,
    )
    assert result.returncode == 0, result.stderr
    out = result.stdout.strip()
    assert out == "ACCESS_DENIED" or out.startswith("ok "), out
