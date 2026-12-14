"""Test hooks are refused without HYPERWARD_TEST_HOOKS=1 / --test-hooks, and the DLL path from the environment is checked.

Risks R18 and R19 in docs/threat-model.md.
"""

from __future__ import annotations

import json
import os
import pathlib
import shutil
import subprocess

import pytest
from test_broker import BROKER
from test_power import child

from hyperward import ErrorCode, HyperWardError, _native

_HAS_DLL = bool(os.environ.get("HYPERWARD_NATIVE_DLL"))
needs_dll = pytest.mark.skipif(
    not _HAS_DLL, reason="set HYPERWARD_NATIVE_DLL to the built DLL"
)
windows_only = pytest.mark.skipif(
    os.name != "nt", reason="the writable-directory check is Windows only"
)

# ---- the broker's --fake --------------------------------------------------------------------------


def _run_broker(
    tmp_path: pathlib.Path, *flags: str, env: dict[str, str] | None = None
) -> subprocess.CompletedProcess[str]:
    config = tmp_path / "broker.json"
    config.write_text(
        json.dumps({"callers": [{"sid": "S-1-5-32-545", "tiers": ["read"]}]})
    )
    environ = {k: v for k, v in os.environ.items() if not k.startswith("HYPERWARD_")}
    environ.update(env or {})
    return subprocess.run(
        [
            str(BROKER),
            "--config",
            str(config),
            "--pipe",
            "hw-hooks-" + os.urandom(6).hex(),
            *flags,
        ],
        env=environ,
        capture_output=True,
        text=True,
        check=False,
        timeout=60,
    )


@pytest.mark.skipif(not BROKER.exists(), reason=f"broker not built: {BROKER}")
@pytest.mark.parametrize("env", [{}, {"HYPERWARD_TEST_HOOKS": "1"}])
def test_the_broker_refuses_fake_without_its_flag_even_with_the_variable(
    tmp_path: pathlib.Path, env: dict[str, str]
) -> None:
    result = _run_broker(tmp_path, "--fake", env=env)
    assert result.returncode == 1
    assert "--test-hooks" in result.stderr
    assert "--fake" in result.stderr


# ---- the DLL's fake backend and guest loopback ------------------------------------------------------


@needs_dll
@pytest.mark.parametrize("value", ["", "0", "true"])
def test_the_dll_refuses_the_fake_backend_without_the_opt_in(value: str) -> None:
    out = child(
        """
        import hyperward
        try:
            hyperward.list_vms()
        except hyperward.HyperWardError as e:
            print(e.code.name, "|", e.message)
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_TEST_HOOKS=value,
    )
    assert out[0].startswith("POLICY_DENIED | ")
    assert "HYPERWARD_TEST_HOOKS=1" in out[0]
    assert "HYPERWARD_BACKEND=fake" in out[0]


@needs_dll
def test_the_dll_runs_the_fake_backend_with_the_opt_in() -> None:
    out = child(
        "import hyperward; print([v.name for v in hyperward.list_vms()])",
        HYPERWARD_BACKEND="fake",
        HYPERWARD_TEST_HOOKS="1",
    )
    assert out == ["['fake-vm']"]


@needs_dll
def test_the_dll_refuses_the_guest_loopback_without_the_opt_in() -> None:
    out = child(
        """
        from hyperward import HyperWardError, guest
        try:
            guest.connect("00000000-0000-0000-0000-000000000001", timeout=1)
        except HyperWardError as e:
            print(e.code.name, "|", e.message)
        """,
        HYPERWARD_POLICY="read,guest-exec",
        HYPERWARD_GUEST_LOOPBACK_TCP="1",
        HYPERWARD_TEST_HOOKS="",
    )
    assert out[0].startswith("POLICY_DENIED | ")
    assert "HYPERWARD_TEST_HOOKS=1" in out[0]
    assert "HYPERWARD_GUEST_LOOPBACK_TCP" in out[0]


@needs_dll
def test_the_guest_loopback_with_the_opt_in_reaches_the_connect_not_the_refusal() -> (
    None
):
    # Port 1 has no listener, so the connect fails: that is a backend failure, proving the hook ran.
    out = child(
        """
        from hyperward import HyperWardError, guest
        try:
            guest.connect("00000000-0000-0000-0000-000000000001", timeout=1)
        except HyperWardError as e:
            print(e.code.name)
        """,
        HYPERWARD_POLICY="read,guest-exec",
        HYPERWARD_GUEST_LOOPBACK_TCP="1",
        HYPERWARD_TEST_HOOKS="1",
    )
    assert out[0] != "POLICY_DENIED"


# ---- the DLL path -----------------------------------------------------------------------------------


@pytest.fixture
def dll_file(tmp_path: pathlib.Path) -> pathlib.Path:
    path = tmp_path / "hyperward_native.dll"
    path.write_bytes(b"not a real dll")
    return path


def test_a_relative_dll_path_is_refused(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("HYPERWARD_NATIVE_DLL", "hyperward_native.dll")
    with pytest.raises(HyperWardError) as info:
        _native._default_dll_path()
    assert info.value.code is ErrorCode.INVALID_ARGUMENT
    assert "absolute" in info.value.message


def test_a_missing_dll_is_refused_and_the_error_shows_the_path(
    monkeypatch: pytest.MonkeyPatch, tmp_path: pathlib.Path
) -> None:
    missing = tmp_path / "nope.dll"
    monkeypatch.setenv("HYPERWARD_NATIVE_DLL", str(missing))
    with pytest.raises(HyperWardError) as info:
        _native._default_dll_path()
    assert info.value.code is ErrorCode.INVALID_ARGUMENT
    assert str(missing) in info.value.message


def test_a_directory_is_not_a_dll(
    monkeypatch: pytest.MonkeyPatch, tmp_path: pathlib.Path
) -> None:
    monkeypatch.setenv("HYPERWARD_NATIVE_DLL", str(tmp_path))
    with pytest.raises(HyperWardError) as info:
        _native._default_dll_path()
    assert "not a file" in info.value.message


@windows_only
def test_a_dll_in_a_folder_a_user_can_write_is_refused(
    monkeypatch: pytest.MonkeyPatch, dll_file: pathlib.Path, tmp_path: pathlib.Path
) -> None:
    monkeypatch.setattr(
        _native, "__file__", str(tmp_path / "pkg" / "_native.py")
    )  # no packaged DLL beside it
    monkeypatch.setenv("HYPERWARD_NATIVE_DLL", str(dll_file))
    monkeypatch.delenv("HYPERWARD_ALLOW_UNSAFE_DLL")
    with pytest.raises(HyperWardError) as info:
        _native._default_dll_path()
    assert info.value.code is ErrorCode.POLICY_DENIED
    assert str(dll_file.resolve()) in info.value.message
    assert "HYPERWARD_ALLOW_UNSAFE_DLL=1" in info.value.message


@windows_only
def test_the_escape_hatch_lets_that_dll_through_as_a_resolved_path(
    monkeypatch: pytest.MonkeyPatch, dll_file: pathlib.Path
) -> None:
    monkeypatch.setenv("HYPERWARD_NATIVE_DLL", str(dll_file))
    monkeypatch.setenv("HYPERWARD_ALLOW_UNSAFE_DLL", "1")
    assert _native._default_dll_path() == dll_file.resolve()


@windows_only
def test_a_dll_where_only_administrators_write_is_accepted(
    monkeypatch: pytest.MonkeyPatch, tmp_path: pathlib.Path
) -> None:
    monkeypatch.setattr(
        _native, "__file__", str(tmp_path / "pkg" / "_native.py")
    )  # no packaged DLL beside it
    kernel32 = (
        pathlib.Path(os.environ.get("SystemRoot", r"C:\Windows"))
        / "System32"
        / "kernel32.dll"
    )
    monkeypatch.setenv("HYPERWARD_NATIVE_DLL", str(kernel32))
    monkeypatch.delenv("HYPERWARD_ALLOW_UNSAFE_DLL")
    assert _native._default_dll_path() == kernel32.resolve()


def test_the_packaged_dll_wins_over_the_variable_unless_the_hatch_is_set(
    monkeypatch: pytest.MonkeyPatch, tmp_path: pathlib.Path, dll_file: pathlib.Path
) -> None:
    package = tmp_path / "pkg"
    (package / "_bin").mkdir(parents=True)
    packaged = package / "_bin" / "hyperward_native.dll"
    shutil.copy(dll_file, packaged)
    monkeypatch.setattr(_native, "__file__", str(package / "_native.py"))
    monkeypatch.setenv("HYPERWARD_NATIVE_DLL", str(dll_file))

    monkeypatch.delenv("HYPERWARD_ALLOW_UNSAFE_DLL")
    with pytest.warns(UserWarning, match="HYPERWARD_NATIVE_DLL is ignored"):
        assert _native._default_dll_path() == packaged

    monkeypatch.setenv("HYPERWARD_ALLOW_UNSAFE_DLL", "1")
    assert _native._default_dll_path() == dll_file.resolve()


def test_without_the_variable_the_packaged_path_is_used(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.delenv("HYPERWARD_NATIVE_DLL", raising=False)
    assert _native._default_dll_path().name == "hyperward_native.dll"
    assert _native._default_dll_path().parent.name == "_bin"


# ---- the DLL override check fails closed -----------------------------------------------------------


class _FakeAdvapi:
    """Stands in for ctypes.WinDLL('advapi32'): every call reports failure."""

    def __init__(self, status: int = 5) -> None:
        self.status = status
        self.GetNamedSecurityInfoW = self._named
        self.ConvertSidToStringSidW = lambda *a: 0
        self.GetAclInformation = lambda *a: 0
        self.GetAce = lambda *a: 0

    def _named(self, *args: object) -> int:
        return self.status


@windows_only
def test_an_unreadable_acl_is_a_finding_not_a_pass(
    monkeypatch: pytest.MonkeyPatch, tmp_path: pathlib.Path
) -> None:
    real = _native.ctypes.WinDLL

    def fake(name: str, *a: object, **k: object) -> object:
        return _FakeAdvapi(status=5) if name == "advapi32" else real(name, *a, **k)

    monkeypatch.setattr(_native.ctypes, "WinDLL", fake)
    assert _native._untrusted_writers(tmp_path) == [_native._UNREADABLE]


@windows_only
def test_an_exception_while_reading_the_acl_is_a_finding_not_a_pass(
    monkeypatch: pytest.MonkeyPatch, tmp_path: pathlib.Path
) -> None:
    def boom(name: str, *a: object, **k: object) -> object:
        raise OSError("advapi32 not available")

    monkeypatch.setattr(_native.ctypes, "WinDLL", boom)
    assert _native._untrusted_writers(tmp_path) == [_native._UNREADABLE]


@windows_only
def test_the_override_is_refused_when_the_acl_cannot_be_read(
    monkeypatch: pytest.MonkeyPatch, dll_file: pathlib.Path
) -> None:
    monkeypatch.delenv("HYPERWARD_ALLOW_UNSAFE_DLL")
    monkeypatch.setattr(_native, "_location_problem", lambda path: None)
    monkeypatch.setattr(
        _native, "_untrusted_writers", lambda path: [_native._UNREADABLE]
    )
    with pytest.raises(HyperWardError) as info:
        _native._checked_override(str(dll_file))
    assert info.value.code is ErrorCode.POLICY_DENIED
    monkeypatch.setenv("HYPERWARD_ALLOW_UNSAFE_DLL", "1")
    assert _native._checked_override(str(dll_file)) == dll_file.resolve()


@windows_only
def test_a_unc_path_is_refused_without_asking_the_acl(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(
        _native,
        "_drive_type",
        lambda root: pytest.fail("a UNC path has no drive to classify"),
    )
    assert "network path" in (
        _native._location_problem(pathlib.PureWindowsPath(r"\\server\share\x.dll"))
        or ""
    )  # type: ignore[arg-type]


@windows_only
@pytest.mark.parametrize("kind", [0, 1, 2, 4, 5, 6])
def test_a_drive_that_is_not_a_fixed_disk_is_refused(
    monkeypatch: pytest.MonkeyPatch, kind: int
) -> None:
    monkeypatch.setattr(_native, "_drive_type", lambda root: kind)
    problem = _native._location_problem(pathlib.PureWindowsPath(r"Z:\bin\x.dll"))  # type: ignore[arg-type]
    assert problem is not None
    assert f"drive type {kind}" in problem


@windows_only
def test_a_fixed_drive_passes_the_location_check_and_an_unclassifiable_one_does_not(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    path = pathlib.PureWindowsPath(r"C:\Program Files\x.dll")
    monkeypatch.setattr(_native, "_drive_type", lambda root: 3)
    assert _native._location_problem(path) is None  # type: ignore[arg-type]

    def boom(root: str) -> int:
        raise OSError("no kernel32")

    monkeypatch.setattr(_native, "_drive_type", boom)
    assert "could not be classified" in (_native._location_problem(path) or "")  # type: ignore[arg-type]


@windows_only
def test_the_override_on_a_network_drive_is_refused_unless_the_hatch_is_set(
    monkeypatch: pytest.MonkeyPatch, dll_file: pathlib.Path
) -> None:
    monkeypatch.delenv("HYPERWARD_ALLOW_UNSAFE_DLL")
    monkeypatch.setattr(_native, "_drive_type", lambda root: 4)
    with pytest.raises(HyperWardError) as info:
        _native._checked_override(str(dll_file))
    assert "not on a local fixed disk" in info.value.message
    monkeypatch.setenv("HYPERWARD_ALLOW_UNSAFE_DLL", "1")
    assert _native._checked_override(str(dll_file)) == dll_file.resolve()


def test_load_without_any_dll_names_the_fix(
    monkeypatch: pytest.MonkeyPatch, tmp_path: pathlib.Path
) -> None:
    package = tmp_path / "pkg"
    package.mkdir()
    monkeypatch.setattr(_native, "__file__", str(package / "_native.py"))
    monkeypatch.setattr(_native, "_instance", None)
    monkeypatch.delenv("HYPERWARD_NATIVE_DLL", raising=False)
    with pytest.raises(HyperWardError, match="publish-native.ps1") as info:
        _native.load()
    assert info.value.code is ErrorCode.NOT_FOUND
