"""ctypes binding over hyperward_native.dll.

Every export has argtypes/restype declared; without them ctypes truncates pointers.
Strings returned by the DLL are UTF-8 and must be released with hw_free.
"""

from __future__ import annotations

import contextlib
import ctypes
import json
import os
import pathlib
import threading
import warnings
from collections.abc import Callable, Iterator
from typing import Any, Protocol

from .errors import ErrorCode, HyperWardError
from .models import VmInfo


def _text(value: str, what: str) -> bytes:
    """UTF-8 for a c_char_p argument. ctypes stops at an embedded NUL, so "Web\\x00x" would reach the library as "Web"; refuse it."""
    if "\x00" in value:
        raise HyperWardError(
            ErrorCode.INVALID_ARGUMENT, f"A {what} cannot contain a NUL character."
        )
    return value.encode("utf-8")


def _ascii(value: str, what: str) -> bytes:
    """ASCII for a c_char_p argument that is an id or a fixed word. The broker answers a malformed one with INVALID_ARGUMENT, so
    this does the same instead of raising UnicodeEncodeError, and refuses a NUL for the reason `_text` does."""
    if "\x00" in value:
        raise HyperWardError(
            ErrorCode.INVALID_ARGUMENT, f"A {what} cannot contain a NUL character."
        )
    try:
        return value.encode("ascii")
    except UnicodeEncodeError:
        raise HyperWardError(
            ErrorCode.INVALID_ARGUMENT, f"A {what} is ASCII only."
        ) from None


def _secret_utf8(value: str) -> bytes:
    """UTF-8 for text that may be a password: no error carries any of it (a UnicodeEncodeError would hold the whole string)."""
    if "\x00" not in value:
        try:
            return value.encode("utf-8")
        except UnicodeEncodeError:
            pass
    raise HyperWardError(
        ErrorCode.INVALID_ARGUMENT, "The text holds a NUL or an unpaired surrogate."
    )


ABI_VERSION = 17
_DLL_NAME = "hyperward_native.dll"

_c_char_pp = ctypes.POINTER(ctypes.c_void_p)


class _Exports(Protocol):
    """The subset of the DLL the binding uses. Tests provide a fake with this shape."""

    def hw_abi_version(self) -> int: ...
    def hw_list_vms(self, out: Any) -> int: ...
    def hw_last_error_message(self, out: Any) -> int: ...
    def hw_free(self, p: Any) -> None: ...
    def hw_job_watch(self, callback: Any) -> int: ...


_JOB_CALLBACK = ctypes.CFUNCTYPE(ctypes.c_int, ctypes.c_int)


def _declare(lib: ctypes.CDLL) -> ctypes.CDLL:
    lib.hw_abi_version.argtypes = []
    lib.hw_abi_version.restype = ctypes.c_int
    lib.hw_list_vms.argtypes = [_c_char_pp]
    lib.hw_list_vms.restype = ctypes.c_int
    lib.hw_last_error_message.argtypes = [_c_char_pp]
    lib.hw_last_error_message.restype = ctypes.c_int
    lib.hw_free.argtypes = [ctypes.c_void_p]
    lib.hw_free.restype = None
    # Guest sessions (ABI 2). Every call returns an ErrorCode as int.
    i64, u32, i32 = ctypes.c_int64, ctypes.c_uint32, ctypes.c_int32
    signatures: dict[str, list[Any]] = {
        "hw_guest_open": [ctypes.c_char_p, i32, ctypes.POINTER(i64)],
        "hw_guest_hello": [i64, _c_char_pp],
        "hw_guest_start": [i64, ctypes.c_char_p, ctypes.POINTER(u32)],
        "hw_guest_read": [i64, u32, i32, _c_char_pp],
        "hw_guest_write": [i64, u32, ctypes.c_char_p, i32],
        "hw_guest_resize": [i64, u32, i32, i32],
        "hw_guest_kill": [i64, u32],
        "hw_guest_close": [i64],
    }
    # Policy (ABI 3).
    signatures["hw_policy_get"] = [_c_char_pp]
    signatures["hw_policy_restrict"] = [ctypes.c_char_p, _c_char_pp]
    # VM power (ABI 4).
    signatures["hw_vm_power"] = [ctypes.c_char_p, ctypes.c_char_p]
    # Checkpoints (ABI 5).
    signatures["hw_checkpoint_list"] = [ctypes.c_char_p, _c_char_pp]
    signatures["hw_checkpoint_create"] = [ctypes.c_char_p, ctypes.c_char_p, _c_char_pp]
    signatures["hw_checkpoint_apply"] = [ctypes.c_char_p, ctypes.c_char_p]
    signatures["hw_checkpoint_delete"] = [ctypes.c_char_p, ctypes.c_char_p]
    # Create a VM and read its settings (ABI 6).
    signatures["hw_vm_create"] = [ctypes.c_char_p, _c_char_pp]
    signatures["hw_vm_get"] = [ctypes.c_char_p, _c_char_pp]
    # Virtual disks (ABI 7).
    signatures["hw_vhd_create"] = [ctypes.c_char_p, _c_char_pp]
    signatures["hw_vm_disks"] = [ctypes.c_char_p, _c_char_pp]
    signatures["hw_vm_disk_attach"] = [ctypes.c_char_p, ctypes.c_char_p, _c_char_pp]
    signatures["hw_vm_disk_detach"] = [ctypes.c_char_p, ctypes.c_char_p]
    # Virtual DVD drives (ABI 14).
    signatures["hw_vm_dvd_drives"] = [ctypes.c_char_p, _c_char_pp]
    signatures["hw_vm_dvd_add"] = [ctypes.c_char_p, ctypes.c_char_p, _c_char_pp]
    signatures["hw_vm_dvd_insert"] = [
        ctypes.c_char_p,
        ctypes.c_char_p,
        ctypes.c_char_p,
        _c_char_pp,
    ]
    signatures["hw_vm_dvd_eject"] = [ctypes.c_char_p, ctypes.c_char_p]
    signatures["hw_vm_dvd_remove"] = [ctypes.c_char_p, ctypes.c_char_p]
    # Virtual switches and VM adapters (ABI 8).
    signatures["hw_vswitch_list"] = [_c_char_pp]
    signatures["hw_vswitch_create"] = [ctypes.c_char_p, _c_char_pp]
    signatures["hw_vswitch_delete"] = [ctypes.c_char_p]
    signatures["hw_vm_nics"] = [ctypes.c_char_p, _c_char_pp]
    signatures["hw_vm_nic_add"] = [ctypes.c_char_p, ctypes.c_char_p, _c_char_pp]
    signatures["hw_vm_nic_connect"] = [
        ctypes.c_char_p,
        ctypes.c_char_p,
        ctypes.c_char_p,
    ]
    signatures["hw_vm_nic_remove"] = [ctypes.c_char_p, ctypes.c_char_p]
    # Change a VM's settings and the host's enhanced session mode (ABI 9).
    signatures["hw_vm_modify"] = [ctypes.c_char_p, ctypes.c_char_p, _c_char_pp]
    signatures["hw_host_get"] = [_c_char_pp]
    signatures["hw_host_set"] = [ctypes.c_char_p, _c_char_pp]
    # Export and import a VM (ABI 10).
    signatures["hw_vm_export"] = [ctypes.c_char_p, ctypes.c_char_p, _c_char_pp]
    signatures["hw_vm_import"] = [ctypes.c_char_p, _c_char_pp]
    # Delete a VM (ABI 11).
    signatures["hw_vm_delete"] = [ctypes.c_char_p, ctypes.c_char_p]
    # The table of broker operations and their status (ABI 12).
    signatures["hw_capabilities"] = [_c_char_pp]
    # A VM's screen thumbnail (ABI 13). Arguments: VM id, width, height, out JSON.
    signatures["hw_vm_thumbnail"] = [
        ctypes.c_char_p,
        ctypes.c_int,
        ctypes.c_int,
        _c_char_pp,
    ]
    # Guest integration services (ABI 16).
    signatures["hw_vm_guest_info"] = [ctypes.c_char_p, _c_char_pp]
    signatures["hw_vm_copy_file_to_guest"] = [
        ctypes.c_char_p,
        ctypes.c_char_p,
        _c_char_pp,
    ]
    # Screen size and console keyboard and mouse input (ABI 15).
    signatures["hw_vm_screen_size"] = [ctypes.c_char_p, _c_char_pp]
    signatures["hw_vm_type_text"] = [ctypes.c_char_p, ctypes.c_char_p]
    signatures["hw_vm_press_keys"] = [ctypes.c_char_p, ctypes.c_char_p]
    signatures["hw_vm_ctrl_alt_del"] = [ctypes.c_char_p]
    signatures["hw_vm_type_scancodes"] = [
        ctypes.c_char_p,
        ctypes.c_char_p,
        ctypes.c_int,
    ]
    signatures["hw_vm_mouse_move"] = [
        ctypes.c_char_p,
        ctypes.c_int,
        ctypes.c_int,
        _c_char_pp,
    ]
    signatures["hw_vm_mouse_click"] = [ctypes.c_char_p, ctypes.c_int]
    signatures["hw_vm_mouse_scroll"] = [ctypes.c_char_p, ctypes.c_int]
    signatures["hw_job_watch"] = [_JOB_CALLBACK]
    for name, argtypes in signatures.items():
        fn = getattr(lib, name)
        fn.argtypes = argtypes
        fn.restype = ctypes.c_int
    return lib


_ALLOW_UNSAFE = "HYPERWARD_ALLOW_UNSAFE_DLL"

# Accounts that may own or write the DLL and its directory: SYSTEM, Administrators, TrustedInstaller.
_TRUSTED_SIDS = frozenset(
    {
        "S-1-5-18",
        "S-1-5-32-544",
        "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464",
    }
)
# Write data / add file, append / add subdirectory, delete child, delete, write DAC, write owner, generic all/write.
_WRITE_MASK = 0x2 | 0x4 | 0x40 | 0x10000 | 0x40000 | 0x80000 | 0x10000000 | 0x40000000
_INHERIT_ONLY = 0x08


_UNREADABLE = "(its permissions could not be read)"
_DRIVE_FIXED = 3


def _drive_type(root: str) -> int:
    """GetDriveTypeW for a root such as 'C:\\': 3 is a local fixed disk, 4 a network drive, 2 removable, 5 optical."""
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.GetDriveTypeW.argtypes = [ctypes.c_wchar_p]
    kernel.GetDriveTypeW.restype = ctypes.c_uint
    return int(kernel.GetDriveTypeW(root))


def _location_problem(path: pathlib.Path) -> str | None:
    """Why `path` is not on a local fixed disk (a network share, a mapped network drive, a removable or optical drive), or None.

    Fails closed: if the drive cannot be classified, the location is refused.
    """
    if os.name != "nt":
        return None
    text = str(path)
    if text.startswith("\\\\"):
        return f"{path} is on a network path"
    drive = path.drive
    if len(drive) != 2 or drive[1] != ":":
        return f"{path} is not on a drive letter"
    try:
        kind = _drive_type(drive + "\\")
    except (OSError, AttributeError, ValueError):
        return f"the drive of {path} could not be classified"
    if kind != _DRIVE_FIXED:
        return f"{path} is not on a local fixed disk (drive type {kind})"
    return None


def _untrusted_writers(path: pathlib.Path) -> list[str]:
    """SIDs outside the trusted set that own `path` or hold an allow entry granting write on it.

    Windows only, from the object's own DACL (an inherited entry is already in it). Deny entries, group
    membership and the directories above the DLL's directory are not evaluated, so this finds the common mistake
    (a user-writable folder) and is not a proof. Fails closed: if the owner or the access list cannot be read the
    answer is a finding, never an empty list.
    """
    if os.name != "nt":
        return []
    try:
        return _read_untrusted_writers(path)
    except (OSError, AttributeError, ValueError):
        return [_UNREADABLE]


def _read_untrusted_writers(path: pathlib.Path) -> list[str]:
    """The body of `_untrusted_writers`; raises OSError for anything it cannot read."""
    import ctypes.wintypes as wt

    advapi = ctypes.WinDLL("advapi32", use_last_error=True)
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    advapi.GetNamedSecurityInfoW.argtypes = [
        wt.LPCWSTR,
        ctypes.c_int,
        wt.DWORD,
        *([ctypes.c_void_p] * 5),
    ]
    advapi.GetNamedSecurityInfoW.restype = wt.DWORD
    advapi.ConvertSidToStringSidW.argtypes = [
        ctypes.c_void_p,
        ctypes.POINTER(wt.LPWSTR),
    ]
    advapi.GetAclInformation.argtypes = [
        ctypes.c_void_p,
        ctypes.c_void_p,
        wt.DWORD,
        ctypes.c_int,
    ]
    advapi.GetAce.argtypes = [
        ctypes.c_void_p,
        wt.DWORD,
        ctypes.POINTER(ctypes.c_void_p),
    ]
    kernel.LocalFree.argtypes = [ctypes.c_void_p]

    def sid_text(sid: int | None) -> str:
        out = wt.LPWSTR()
        if not sid or not advapi.ConvertSidToStringSidW(sid, ctypes.byref(out)):
            raise OSError("cannot read a SID")
        try:
            return out.value or ""
        finally:
            kernel.LocalFree(ctypes.cast(out, ctypes.c_void_p))

    owner, dacl, descriptor = ctypes.c_void_p(), ctypes.c_void_p(), ctypes.c_void_p()
    # SE_FILE_OBJECT, OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION
    status = advapi.GetNamedSecurityInfoW(
        str(path),
        1,
        0x1 | 0x4,
        ctypes.byref(owner),
        None,
        ctypes.byref(dacl),
        None,
        ctypes.byref(descriptor),
    )
    if status != 0:
        return [_UNREADABLE]
    try:
        found: list[str] = []
        owner_sid = sid_text(owner.value)
        if owner_sid not in _TRUSTED_SIDS:
            found.append(f"{owner_sid} (owner)")
        if not dacl.value:
            found.append("everyone (no access list)")
            return found
        info = (wt.DWORD * 3)()  # AceCount, AclBytesInUse, AclBytesFree
        if not advapi.GetAclInformation(dacl, info, ctypes.sizeof(info), 2):
            raise OSError("cannot read the access list")
        for index in range(info[0]):
            ace = ctypes.c_void_p()
            if not advapi.GetAce(dacl, index, ctypes.byref(ace)) or not ace.value:
                raise OSError("cannot read an access list entry")
            ace_type = ctypes.c_ubyte.from_address(ace.value).value
            flags = ctypes.c_ubyte.from_address(ace.value + 1).value
            mask = wt.DWORD.from_address(ace.value + 4).value
            if ace_type != 0 or flags & _INHERIT_ONLY or not mask & _WRITE_MASK:
                continue
            sid = sid_text(ace.value + 8)
            if sid not in _TRUSTED_SIDS and sid not in found:
                found.append(sid)
        return found
    finally:
        kernel.LocalFree(descriptor)


def _checked_override(text: str) -> pathlib.Path:
    """Validate a DLL path that came from HYPERWARD_NATIVE_DLL and return its resolved form."""
    candidate = pathlib.Path(text)
    if not candidate.is_absolute():
        raise HyperWardError(
            ErrorCode.INVALID_ARGUMENT,
            f"HYPERWARD_NATIVE_DLL must be an absolute path to an existing file, got {text!r}. "
            "A relative path would load whatever the current directory holds.",
        )
    try:
        resolved = candidate.resolve(strict=True)
    except OSError as error:
        raise HyperWardError(
            ErrorCode.INVALID_ARGUMENT,
            f"HYPERWARD_NATIVE_DLL '{candidate}' does not name an existing file ({error.strerror}).",
        ) from error
    if not resolved.is_file():
        raise HyperWardError(
            ErrorCode.INVALID_ARGUMENT,
            f"HYPERWARD_NATIVE_DLL resolves to {resolved}, which is not a file.",
        )
    if os.environ.get(_ALLOW_UNSAFE) != "1":
        where = _location_problem(resolved)
        if where:
            raise HyperWardError(
                ErrorCode.POLICY_DENIED,
                f"Refusing to load {resolved}: {where}, so the code could be replaced or tampered with by whoever "
                f"controls that location. Put the DLL on a local fixed disk where only administrators can write, or set "
                f"{_ALLOW_UNSAFE}=1 (tests only).",
            )
        for target in (resolved, resolved.parent):
            writers = _untrusted_writers(target)
            if writers:
                raise HyperWardError(
                    ErrorCode.POLICY_DENIED,
                    f"Refusing to load {resolved}: {target} can be changed by {', '.join(writers)}, who are not "
                    "administrators, so anyone with that access could replace the code this process runs. Put the DLL "
                    f"where only administrators can write, or set {_ALLOW_UNSAFE}=1 (tests only).",
                )
    return resolved


def _default_dll_path() -> pathlib.Path:
    """The DLL to load: the packaged one, else a validated HYPERWARD_NATIVE_DLL.

    The packaged `_bin` DLL wins when it exists. The variable then replaces it only when
    HYPERWARD_ALLOW_UNSAFE_DLL=1 says so explicitly; without that a warning names the ignored variable.
    """
    packaged = pathlib.Path(__file__).parent / "_bin" / _DLL_NAME
    override = os.environ.get("HYPERWARD_NATIVE_DLL")
    if not override:
        return packaged
    if packaged.is_file() and os.environ.get(_ALLOW_UNSAFE) != "1":
        warnings.warn(
            f"HYPERWARD_NATIVE_DLL is ignored because the packaged DLL {packaged} exists; "
            f"set {_ALLOW_UNSAFE}=1 to override it (tests only).",
            stacklevel=2,
        )
        return packaged
    return _checked_override(override)


class NativeLibrary:
    """Typed wrapper around the C ABI."""

    @contextlib.contextmanager
    def watching(self, observer: Callable[[int], bool]) -> Iterator[None]:
        """Watches the long jobs (export, import, disk creation, file copy) started on this thread inside the block.
        `observer` gets the job's percentage and returns True to cancel it; the call then raises CANCELLED. A job that
        Hyper-V reports as not cancellable runs on. An exception from `observer` (Ctrl+C included) asks to cancel the
        job and is raised when the block ends."""
        failed: list[BaseException] = []

        def report(percent: int) -> int:
            # Nothing may leave a ctypes callback: it would be printed and dropped, and the DLL would read no answer.
            if not failed:
                try:
                    return 1 if observer(percent) else 0
                except BaseException as ex:
                    failed.append(ex)
            return 1

        callback = _JOB_CALLBACK(report)  # kept alive until the watch is removed
        self._lib.hw_job_watch(callback)
        try:
            yield
        finally:
            self._lib.hw_job_watch(_JOB_CALLBACK())
            if failed:
                raise failed[0]

    def __init__(self, exports: _Exports) -> None:
        self._lib = exports
        version = self._lib.hw_abi_version()
        if version != ABI_VERSION:
            raise HyperWardError(
                ErrorCode.INTERNAL,
                f"native ABI version {version} does not match binding version {ABI_VERSION}",
            )

    @classmethod
    def from_path(cls, path: os.PathLike[str] | str) -> NativeLibrary:
        return cls(_declare(ctypes.CDLL(os.fspath(path))))

    def _take_string(self, call: Any) -> str:
        """Call an export that returns a UTF-8 string through an out pointer, then free it."""
        out = ctypes.c_void_p()
        code = call(ctypes.byref(out))
        try:
            if code != ErrorCode.OK:
                raise HyperWardError(ErrorCode.from_value(code), self._last_error())
            if not out.value:
                return ""
            return ctypes.string_at(out.value).decode("utf-8")
        finally:
            if out.value:
                self._lib.hw_free(out)

    def _last_error(self) -> str:
        out = ctypes.c_void_p()
        if (
            self._lib.hw_last_error_message(ctypes.byref(out)) != ErrorCode.OK
            or not out.value
        ):
            return ""
        try:
            return ctypes.string_at(out.value).decode("utf-8", errors="replace")
        finally:
            self._lib.hw_free(out)

    @staticmethod
    def _no_expect_state(expect_state: str | None) -> None:
        """The C ABI has no state precondition, so a caller who asked for one is refused rather than silently unguarded."""
        if expect_state is not None:
            raise HyperWardError(
                ErrorCode.NOT_IMPLEMENTED,
                "expect_state is the broker's: the DLL has no state precondition, so the call was not made. "
                "Set HYPERWARD_BROKER_PIPE to use the broker, or leave expect_state out",
            )

    def subscribe(
        self, *, read_timeout: float | None = None, open_timeout: float = 10.0
    ) -> Any:
        """VM state events are pushed on a broker connection; the DLL has no connection to push on, so this is refused."""
        raise HyperWardError(
            ErrorCode.NOT_IMPLEMENTED,
            "subscribe is the broker's: set HYPERWARD_BROKER_PIPE to use the broker, which pushes VM state events",
        )

    def list_vms(self) -> list[VmInfo]:
        payload = json.loads(self._take_string(self._lib.hw_list_vms))
        return [VmInfo.from_json(item) for item in payload]

    # Policy. Thin and untyped on purpose; hyperward.policy is the public API.

    def policy_get(self) -> str:
        return self._take_string(self._lib.hw_policy_get)  # type: ignore[attr-defined]

    def policy_restrict(self, request: dict[str, list[str]]) -> str:
        lib: Any = self._lib
        return self._take_string(
            lambda out: lib.hw_policy_restrict(json.dumps(request).encode("utf-8"), out)
        )

    def capabilities(self) -> dict[str, Any]:
        """The table of broker operations with their tier and status (the same text the broker's `capabilities` returns)."""
        return json.loads(self._take_string(self._lib.hw_capabilities))  # type: ignore[no-any-return,attr-defined]

    def whoami(self) -> dict[str, Any]:
        """There is no caller identity without the broker, so this is refused (`policy_get` is the DLL's own policy)."""
        raise HyperWardError(
            ErrorCode.NOT_IMPLEMENTED,
            "whoami is the broker's: set HYPERWARD_BROKER_PIPE to use the broker, which identifies its callers",
        )

    def audit_tail(
        self, limit: int | None = None, before: int | None = None
    ) -> dict[str, Any]:
        """There is no audit file without the broker, so this is refused."""
        raise HyperWardError(
            ErrorCode.NOT_IMPLEMENTED,
            "the audit trail is the broker's: set HYPERWARD_BROKER_PIPE to use the broker, which records and serves it",
        )

    def checkpoint_list(self, vm_id: str) -> list[dict[str, Any]]:
        lib: Any = self._lib
        return json.loads(
            self._take_string(
                lambda out: lib.hw_checkpoint_list(_ascii(vm_id, "VM id"), out)
            )
        )

    def checkpoint_create(
        self, vm_id: str, name: str | None, expect_state: str | None = None
    ) -> dict[str, Any]:
        self._no_expect_state(expect_state)
        lib: Any = self._lib
        raw = None if name is None else _text(name, "checkpoint name")
        return json.loads(
            self._take_string(
                lambda out: lib.hw_checkpoint_create(_ascii(vm_id, "VM id"), raw, out)
            )
        )

    def checkpoint_apply(
        self, vm_id: str, checkpoint_id: str, expect_state: str | None = None
    ) -> None:
        self._no_expect_state(expect_state)
        self._check(
            self._lib.hw_checkpoint_apply(  # type: ignore[attr-defined]
                _ascii(vm_id, "VM id"), _ascii(checkpoint_id, "checkpoint id")
            )
        )

    def checkpoint_delete(
        self, vm_id: str, checkpoint_id: str, expect_state: str | None = None
    ) -> None:
        self._no_expect_state(expect_state)
        self._check(
            self._lib.hw_checkpoint_delete(  # type: ignore[attr-defined]
                _ascii(vm_id, "VM id"), _ascii(checkpoint_id, "checkpoint id")
            )
        )

    def vm_create(self, request: dict[str, Any]) -> dict[str, Any]:
        lib: Any = self._lib
        return json.loads(
            self._take_string(
                lambda out: lib.hw_vm_create(json.dumps(request).encode("utf-8"), out)
            )
        )

    def vm_get(self, vm_id: str) -> dict[str, Any]:
        lib: Any = self._lib
        return json.loads(
            self._take_string(lambda out: lib.hw_vm_get(_ascii(vm_id, "VM id"), out))
        )

    def vhd_create(self, request: dict[str, Any]) -> dict[str, Any]:
        lib: Any = self._lib
        return json.loads(
            self._take_string(
                lambda out: lib.hw_vhd_create(json.dumps(request).encode("utf-8"), out)
            )
        )

    def vm_disks(self, vm_id: str) -> list[dict[str, Any]]:
        lib: Any = self._lib
        return json.loads(
            self._take_string(lambda out: lib.hw_vm_disks(_ascii(vm_id, "VM id"), out))
        )

    def vm_disk_attach(
        self, vm_id: str, request: dict[str, Any], expect_state: str | None = None
    ) -> dict[str, Any]:
        self._no_expect_state(expect_state)
        lib: Any = self._lib
        body = json.dumps(request).encode("utf-8")
        return json.loads(
            self._take_string(
                lambda out: lib.hw_vm_disk_attach(_ascii(vm_id, "VM id"), body, out)
            )
        )

    def vm_disk_detach(
        self, vm_id: str, disk_id: str, expect_state: str | None = None
    ) -> None:
        self._no_expect_state(expect_state)
        self._check(
            self._lib.hw_vm_disk_detach(  # type: ignore[attr-defined]
                _ascii(vm_id, "VM id"), _text(disk_id, "disk id")
            )
        )

    def vm_dvd_drives(self, vm_id: str) -> list[dict[str, Any]]:
        lib: Any = self._lib
        return json.loads(
            self._take_string(
                lambda out: lib.hw_vm_dvd_drives(_ascii(vm_id, "VM id"), out)
            )
        )

    def vm_dvd_add(
        self, vm_id: str, request: dict[str, Any], expect_state: str | None = None
    ) -> dict[str, Any]:
        self._no_expect_state(expect_state)
        lib: Any = self._lib
        body = json.dumps(request).encode("utf-8")
        return json.loads(
            self._take_string(
                lambda out: lib.hw_vm_dvd_add(_ascii(vm_id, "VM id"), body, out)
            )
        )

    def vm_dvd_insert(
        self,
        vm_id: str,
        drive_id: str,
        request: dict[str, Any],
        expect_state: str | None = None,
    ) -> dict[str, Any]:
        self._no_expect_state(expect_state)
        lib: Any = self._lib
        body = json.dumps(request).encode("utf-8")
        drive = _text(drive_id, "drive id")
        return json.loads(
            self._take_string(
                lambda out: lib.hw_vm_dvd_insert(
                    _ascii(vm_id, "VM id"), drive, body, out
                )
            )
        )

    def vm_dvd_eject(
        self, vm_id: str, drive_id: str, expect_state: str | None = None
    ) -> None:
        self._no_expect_state(expect_state)
        self._check(
            self._lib.hw_vm_dvd_eject(  # type: ignore[attr-defined]
                _ascii(vm_id, "VM id"), _text(drive_id, "drive id")
            )
        )

    def vm_dvd_remove(
        self, vm_id: str, drive_id: str, expect_state: str | None = None
    ) -> None:
        self._no_expect_state(expect_state)
        self._check(
            self._lib.hw_vm_dvd_remove(  # type: ignore[attr-defined]
                _ascii(vm_id, "VM id"), _text(drive_id, "drive id")
            )
        )

    def vswitch_list(self) -> list[dict[str, Any]]:
        lib: Any = self._lib
        return json.loads(self._take_string(lambda out: lib.hw_vswitch_list(out)))

    def vswitch_create(self, request: dict[str, Any]) -> dict[str, Any]:
        lib: Any = self._lib
        return json.loads(
            self._take_string(
                lambda out: lib.hw_vswitch_create(
                    json.dumps(request).encode("utf-8"), out
                )
            )
        )

    def vswitch_delete(self, switch_id: str) -> None:
        self._check(self._lib.hw_vswitch_delete(_ascii(switch_id, "switch id")))  # type: ignore[attr-defined]

    def vm_nics(self, vm_id: str) -> list[dict[str, Any]]:
        lib: Any = self._lib
        return json.loads(
            self._take_string(lambda out: lib.hw_vm_nics(_ascii(vm_id, "VM id"), out))
        )

    def vm_thumbnail(self, vm_id: str, width: int, height: int) -> dict[str, Any]:
        """The thumbnail as the DLL returns it. A width or height of 0 asks for the default."""
        lib: Any = self._lib
        return json.loads(
            self._take_string(
                lambda out: lib.hw_vm_thumbnail(
                    _ascii(vm_id, "VM id"), width, height, out
                )
            )
        )

    def vm_guest_info(self, vm_id: str) -> dict[str, Any]:
        lib: Any = self._lib
        return json.loads(
            self._take_string(
                lambda out: lib.hw_vm_guest_info(_ascii(vm_id, "VM id"), out)
            )
        )

    def vm_copy_file_to_guest(
        self, vm_id: str, request: dict[str, Any]
    ) -> dict[str, Any]:
        lib: Any = self._lib
        body = json.dumps(request).encode("utf-8")
        return json.loads(
            self._take_string(
                lambda out: lib.hw_vm_copy_file_to_guest(
                    _ascii(vm_id, "VM id"), body, out
                )
            )
        )

    def vm_screen_size(self, vm_id: str) -> dict[str, Any]:
        lib: Any = self._lib
        return json.loads(
            self._take_string(
                lambda out: lib.hw_vm_screen_size(_ascii(vm_id, "VM id"), out)
            )
        )

    def vm_type_text(self, vm_id: str, text: str) -> None:
        raw = _secret_utf8(text)
        lib: Any = self._lib
        self._check(lib.hw_vm_type_text(_ascii(vm_id, "VM id"), raw))

    def vm_press_keys(self, vm_id: str, keys: list[str]) -> None:
        # json.dumps escapes everything outside ASCII, so this cannot fail to encode.
        body = json.dumps(keys).encode("ascii")
        lib: Any = self._lib
        self._check(lib.hw_vm_press_keys(_ascii(vm_id, "VM id"), body))

    def vm_ctrl_alt_del(self, vm_id: str) -> None:
        lib: Any = self._lib
        self._check(lib.hw_vm_ctrl_alt_del(_ascii(vm_id, "VM id")))

    def vm_type_scancodes(self, vm_id: str, scancodes: bytes) -> None:
        lib: Any = self._lib
        self._check(
            lib.hw_vm_type_scancodes(_ascii(vm_id, "VM id"), scancodes, len(scancodes))
        )

    def vm_mouse_move(self, vm_id: str, x: int, y: int) -> dict[str, Any]:
        lib: Any = self._lib
        return json.loads(
            self._take_string(
                lambda out: lib.hw_vm_mouse_move(_ascii(vm_id, "VM id"), x, y, out)
            )
        )

    def vm_mouse_click(self, vm_id: str, button: int) -> None:
        lib: Any = self._lib
        self._check(lib.hw_vm_mouse_click(_ascii(vm_id, "VM id"), button))

    def vm_mouse_scroll(self, vm_id: str, delta: int) -> None:
        lib: Any = self._lib
        self._check(lib.hw_vm_mouse_scroll(_ascii(vm_id, "VM id"), delta))

    def vm_nic_add(
        self, vm_id: str, request: dict[str, Any], expect_state: str | None = None
    ) -> dict[str, Any]:
        self._no_expect_state(expect_state)
        lib: Any = self._lib
        body = json.dumps(request).encode("utf-8")
        return json.loads(
            self._take_string(
                lambda out: lib.hw_vm_nic_add(_ascii(vm_id, "VM id"), body, out)
            )
        )

    def vm_nic_connect(
        self,
        vm_id: str,
        nic_id: str,
        switch_id: str | None,
        expect_state: str | None = None,
    ) -> None:
        self._no_expect_state(expect_state)
        target = None if switch_id is None else _ascii(switch_id, "switch id")
        self._check(
            self._lib.hw_vm_nic_connect(  # type: ignore[attr-defined]
                _ascii(vm_id, "VM id"), _text(nic_id, "adapter id"), target
            )
        )

    def vm_nic_remove(
        self, vm_id: str, nic_id: str, expect_state: str | None = None
    ) -> None:
        self._no_expect_state(expect_state)
        self._check(
            self._lib.hw_vm_nic_remove(  # type: ignore[attr-defined]
                _ascii(vm_id, "VM id"), _text(nic_id, "adapter id")
            )
        )

    def vm_modify(
        self, vm_id: str, patch: dict[str, Any], expect_state: str | None = None
    ) -> dict[str, Any]:
        self._no_expect_state(expect_state)
        lib: Any = self._lib
        body = json.dumps(patch).encode("utf-8")
        return json.loads(
            self._take_string(
                lambda out: lib.hw_vm_modify(_ascii(vm_id, "VM id"), body, out)
            )
        )

    def vm_export(
        self, vm_id: str, request: dict[str, Any], expect_state: str | None = None
    ) -> dict[str, Any]:
        self._no_expect_state(expect_state)
        lib: Any = self._lib
        body = json.dumps(request).encode("utf-8")
        return json.loads(
            self._take_string(
                lambda out: lib.hw_vm_export(_ascii(vm_id, "VM id"), body, out)
            )
        )

    def vm_import(self, request: dict[str, Any]) -> dict[str, Any]:
        lib: Any = self._lib
        body = json.dumps(request).encode("utf-8")
        return json.loads(self._take_string(lambda out: lib.hw_vm_import(body, out)))

    def vm_delete(
        self, vm_id: str, confirm_name: str, expect_state: str | None = None
    ) -> None:
        self._no_expect_state(expect_state)
        self._check(
            self._lib.hw_vm_delete(  # type: ignore[attr-defined]
                _ascii(vm_id, "VM id"), _text(confirm_name, "confirm_name")
            )
        )

    def host_get(self) -> dict[str, Any]:
        lib: Any = self._lib
        return json.loads(self._take_string(lambda out: lib.hw_host_get(out)))

    def host_set(self, patch: dict[str, Any]) -> dict[str, Any]:
        lib: Any = self._lib
        body = json.dumps(patch).encode("utf-8")
        return json.loads(self._take_string(lambda out: lib.hw_host_set(body, out)))

    def vm_power(
        self, vm_id: str, action: str, expect_state: str | None = None
    ) -> None:
        self._no_expect_state(expect_state)
        self._check(
            self._lib.hw_vm_power(  # type: ignore[attr-defined]
                _ascii(vm_id, "VM id"), _ascii(action, "power action")
            )
        )

    # Guest sessions. Thin and untyped on purpose; hyperward.guest is the public API.

    def _check(self, code: int) -> None:
        if code != ErrorCode.OK:
            raise HyperWardError(ErrorCode.from_value(code), self._last_error())

    def guest_open(self, vm_id: str, timeout_ms: int) -> int:
        out = ctypes.c_int64()
        self._check(
            self._lib.hw_guest_open(  # type: ignore[attr-defined]
                _ascii(vm_id, "VM id"), timeout_ms, ctypes.byref(out)
            )
        )
        return out.value

    def guest_hello(self, session: int) -> dict[str, Any]:
        lib: Any = self._lib
        return json.loads(
            self._take_string(lambda out: lib.hw_guest_hello(session, out))
        )

    def guest_start(self, session: int, request: dict[str, Any]) -> int:
        out = ctypes.c_uint32()
        self._check(
            self._lib.hw_guest_start(  # type: ignore[attr-defined]
                session, json.dumps(request).encode("utf-8"), ctypes.byref(out)
            )
        )
        return out.value

    def guest_read(
        self, session: int, channel: int, timeout_ms: int
    ) -> dict[str, Any] | None:
        """The next event, or None if nothing arrived within the timeout."""
        lib: Any = self._lib
        try:
            return json.loads(
                self._take_string(
                    lambda out: lib.hw_guest_read(session, channel, timeout_ms, out)
                )
            )
        except HyperWardError as exc:
            if exc.code is ErrorCode.TIMEOUT:
                return None
            raise

    def guest_write(self, session: int, channel: int, data: bytes) -> None:
        self._check(self._lib.hw_guest_write(session, channel, data, len(data)))  # type: ignore[attr-defined]

    def guest_resize(self, session: int, channel: int, cols: int, rows: int) -> None:
        self._check(self._lib.hw_guest_resize(session, channel, cols, rows))  # type: ignore[attr-defined]

    def guest_kill(self, session: int, channel: int) -> None:
        self._check(self._lib.hw_guest_kill(session, channel))  # type: ignore[attr-defined]

    def guest_close(self, session: int) -> None:
        self._check(self._lib.hw_guest_close(session))  # type: ignore[attr-defined]


_lock = threading.Lock()
_instance: NativeLibrary | None = None


def load() -> NativeLibrary:
    """Load the DLL once per process."""
    global _instance
    with _lock:
        if _instance is None:
            path = _default_dll_path()
            if not path.is_file():
                raise HyperWardError(
                    ErrorCode.NOT_FOUND,
                    f"The native library {path} does not exist. Install a hyperward wheel, which ships it, "
                    "or build it with scripts/publish-native.ps1 and set HYPERWARD_NATIVE_DLL to its absolute path.",
                )
            _instance = NativeLibrary.from_path(path)
        return _instance
