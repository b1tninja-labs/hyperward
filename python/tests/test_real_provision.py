"""The provision tier against a real Hyper-V.

Skipped unless HYPERWARD_REAL_HYPERV=1 and the native DLL is available (HYPERWARD_NATIVE_DLL, or the
copy scripts/publish-native.ps1 leaves in hyperward/_bin). Needs an elevated shell or Hyper-V Administrators.

These are the same scenarios scripts/verify-provision.ps1 runs in one pass and records in a JSON file
(docs/real-host-verification.md); use that script when the results are to be pasted back into the docs.
Here each scenario is a test with an independent PowerShell read as its oracle.

Safety: everything made is named hw-prov-*, the tests refuse to start if a VM or switch already has that
prefix, and the cleanup (after the last test, and whatever failed) removes by that prefix only. The host's
enhanced session mode is flipped only with HYPERWARD_REAL_HYPERV_HOST=1, and put back.
"""

from __future__ import annotations

import json
import os
import pathlib
import shutil
import subprocess
import sys
import tempfile
import textwrap
import uuid
from collections.abc import Iterator
from typing import Any

import pytest

PREFIX = "hw-prov-"
_PACKAGE_DIR = pathlib.Path(__file__).resolve().parents[1]
_BUNDLED_DLL = _PACKAGE_DIR / "hyperward" / "_bin" / "hyperward_native.dll"

pytestmark = [
    pytest.mark.skipif(
        not os.environ.get("HYPERWARD_REAL_HYPERV"),
        reason="set HYPERWARD_REAL_HYPERV=1 (needs Hyper-V rights)",
    ),
    pytest.mark.skipif(
        not (os.environ.get("HYPERWARD_NATIVE_DLL") or _BUNDLED_DLL.exists()),
        reason="set HYPERWARD_NATIVE_DLL to the built DLL",
    ),
]


def _ps(script: str) -> str:
    result = subprocess.run(
        ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", script],
        capture_output=True,
        text=True,
        check=False,
    )
    assert result.returncode == 0, result.stdout + result.stderr
    return result.stdout.strip()


def _ps_json(expr: str) -> Any:
    out = _ps(
        f"$ErrorActionPreference='Stop'; ConvertTo-Json -Depth 5 -Compress -InputObject ({expr})"
    )
    return json.loads(out) if out else None


def _prefixed() -> list[str]:
    out = _ps(
        f"@(Get-VM | Where-Object {{ $_.Name.StartsWith('{PREFIX}') }} | ForEach-Object {{ 'vm ' + $_.Name }}) + "
        f"@(Get-VMSwitch | Where-Object {{ $_.Name.StartsWith('{PREFIX}') }} | ForEach-Object {{ 'switch ' + $_.Name }})"
    )
    return out.splitlines() if out else []


@pytest.fixture(scope="module")
def scratch() -> Iterator[pathlib.Path]:
    clash = _prefixed()
    assert not clash, (
        f"refusing to run: these already carry the prefix {PREFIX}: {clash}"
    )
    root = (
        pathlib.Path(os.environ.get("HYPERWARD_SCRATCH_DIR") or tempfile.gettempdir())
        / f"{PREFIX}{uuid.uuid4().hex[:8]}"
    )
    root.mkdir(parents=True)
    try:
        yield root
    finally:
        # by prefix only; the guard above means everything carrying it was made by this module
        _ps(
            f"Get-VM | Where-Object {{ $_.Name.StartsWith('{PREFIX}') }} | ForEach-Object {{"
            " if ($_.State -ne 'Off') { Stop-VM -VM $_ -TurnOff -Force -ErrorAction SilentlyContinue };"
            " Get-VMSnapshot -VM $_ -ErrorAction SilentlyContinue | Remove-VMSnapshot -ErrorAction SilentlyContinue;"
            " Start-Sleep -Seconds 3; Remove-VM -VM $_ -Force -ErrorAction SilentlyContinue };"
            f"Get-VMSwitch | Where-Object {{ $_.Name.StartsWith('{PREFIX}') }} | Remove-VMSwitch -Force -ErrorAction SilentlyContinue"
        )
        shutil.rmtree(root, ignore_errors=True)
        left = _prefixed()
        assert not left, f"cleanup left {left}; remove them by hand"


def child(scratch: pathlib.Path, code: str, **env: str) -> Any:
    """Runs `code` in a fresh process (policy is read when the library first loads) and returns the JSON it prints last."""
    environ = {
        k: v for k, v in os.environ.items() if not k.startswith("HYPERWARD_POLICY")
    }
    environ.update(
        HYPERWARD_POLICY="read,operate,provision,destructive",
        HYPERWARD_POLICY_PATHS=str(scratch),
        HYPERWARD_POLICY_LIMITS="memory_mb=2048,processors=4,vms=1000,disk_gb=4",
        HYPERWARD_POLICY_SWITCHES="private",
    )
    environ["HYPERWARD_ALLOW_UNSAFE_DLL"] = (
        "1"  # the test DLL sits in a user-writable build folder
    )
    environ.update(env)
    result = subprocess.run(
        [sys.executable, "-c", textwrap.dedent(code)],
        env=environ,
        cwd=_PACKAGE_DIR,
        capture_output=True,
        text=True,
        check=False,
    )
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout.strip().splitlines()[-1])


def name(tag: str) -> str:
    return f"{PREFIX}t{uuid.uuid4().hex[:6]}-{tag}"


def vm_oracle(vm_id: str) -> dict[str, Any]:
    return _ps_json(
        f"& {{ $v = Get-VM -Id '{vm_id}'; $m = Get-VMMemory -VM $v; $p = Get-VMProcessor -VM $v;"
        " $sb = $null; if ($v.Generation -eq 2) { $sb = (Get-VMFirmware -VM $v).SecureBoot.ToString() };"
        " [pscustomobject]@{ Name=$v.Name; Generation=[int]$v.Generation; State=$v.State.ToString();"
        " MemoryMB=[int]($m.Startup/1MB); Processors=[int]$p.Count; SecureBoot=$sb;"
        " Transport=$v.EnhancedSessionTransportType.ToString() } }"
    )


def test_create_vm_gen1_and_gen2_match_get_vm(scratch: pathlib.Path) -> None:
    g2, g1 = name("g2"), name("g1")
    out = child(
        scratch,
        f"""
        import json, hyperward
        a = hyperward.create_vm("{g2}", generation=2, memory_mb=512, processors=2, secure_boot=True)
        b = hyperward.create_vm("{g1}", generation=1, memory_mb=512, processors=1)
        print(json.dumps([str(a.id), str(b.id)]))
        """,
    )
    a = vm_oracle(out[0])
    b = vm_oracle(out[1])
    assert (
        a["Name"],
        a["Generation"],
        a["MemoryMB"],
        a["Processors"],
        a["SecureBoot"],
        a["State"],
    ) == (g2, 2, 512, 2, "On", "Off")
    assert (b["Name"], b["Generation"], b["MemoryMB"], b["Processors"], b["State"]) == (
        g1,
        1,
        512,
        1,
        "Off",
    )


def test_create_vm_refusals_make_nothing(scratch: pathlib.Path) -> None:
    n = name("dup")
    out = child(
        scratch,
        f"""
        import json, hyperward
        from hyperward import HyperWardError
        hyperward.create_vm("{n}", memory_mb=512)
        def code(fn):
            try:
                fn()
            except HyperWardError as e:
                return e.code.name
            return "OK"
        print(json.dumps({{
            "duplicate": code(lambda: hyperward.create_vm("{n}")),
            "gen1_secure_boot": code(lambda: hyperward.create_vm("{n}-g1sb", generation=1, secure_boot=True)),
            "over_limit": code(lambda: hyperward.create_vm("{n}-big", memory_mb=4096)),
        }}))
        """,
    )
    assert out == {
        "duplicate": "ALREADY_EXISTS",
        "gen1_secure_boot": "INVALID_ARGUMENT",
        "over_limit": "POLICY_DENIED",
    }
    names = _ps(
        f"(Get-VM | Where-Object {{ $_.Name.StartsWith('{n}') }} | ForEach-Object {{ $_.Name }}) -join ','"
    )
    assert names == n


def test_vhd_create_attach_detach(scratch: pathlib.Path) -> None:
    vm, disk = name("disk"), scratch / "disk-a.vhdx"
    out = child(
        scratch,
        f"""
        import json, hyperward
        v = hyperward.create_vm("{vm}", generation=2, memory_mb=512)
        made = hyperward.create_vhd(r"{disk}", 1)
        d = hyperward.attach_disk(v.id, r"{disk}")
        listed = [x.path for x in hyperward.list_disks(v.id)]
        print(json.dumps({{"id": str(v.id), "size_gb": made.size_gb, "kind": made.kind, "listed": listed, "disk": d.id}}))
        """,
    )
    vhd = _ps_json(
        f"Get-VHD -Path '{disk}' | ForEach-Object {{ [pscustomobject]@{{ Type=$_.VhdType.ToString(); Size=[int64]$_.Size }} }}"
    )
    assert (out["size_gb"], out["kind"], vhd["Type"], vhd["Size"]) == (
        1,
        "dynamic",
        "Dynamic",
        1024**3,
    )
    drives = _ps_json(
        f"@(Get-VM -Id '{out['id']}' | Get-VMHardDiskDrive | ForEach-Object {{ $_.Path }})"
    )
    assert [os.path.normcase(p) for p in drives] == [os.path.normcase(str(disk))]
    assert [os.path.normcase(p) for p in out["listed"]] == [os.path.normcase(str(disk))]
    child(
        scratch,
        f"import hyperward; hyperward.detach_disk('{out['id']}', '{out['disk']}')",
    )
    assert not _ps_json(f"@(Get-VM -Id '{out['id']}' | Get-VMHardDiskDrive)")
    assert disk.exists(), "detaching must leave the file"


def test_vhd_path_refusals_create_no_file(scratch: pathlib.Path) -> None:
    canary = f"{PREFIX}canary-{uuid.uuid4().hex[:6]}"
    cases = [
        str(scratch.parent / f"{canary}.vhdx"),
        f"{scratch}\\..\\{canary}.vhdx",
        f"{scratch}-x\\{canary}.vhdx",
        f"\\\\{PREFIX}no-such-host\\share\\{canary}.vhdx",
        f"C:\\Windows\\{canary}.vhdx",
    ]
    try:
        out = child(
            scratch,
            f"""
            import json, hyperward
            from hyperward import HyperWardError
            codes = []
            for p in json.loads(r'''{json.dumps(cases)}'''):
                try:
                    hyperward.create_vhd(p, 1)
                    codes.append("OK")
                except HyperWardError as e:
                    codes.append(e.code.name)
            print(json.dumps(codes))
            """,
        )
        assert out == ["POLICY_DENIED"] * len(cases)
        assert not any(os.path.exists(c) for c in cases)
    finally:
        for c in cases:
            if canary in c and os.path.isfile(c):
                os.remove(c)


def test_switch_and_adapter_lifecycle(scratch: pathlib.Path) -> None:
    vm, sw_a, sw_b = name("nic"), name("swA"), name("swB")
    before = sorted(
        _ps_json("@(Get-NetAdapter -IncludeHidden | ForEach-Object { $_.Name })") or []
    )
    out = child(
        scratch,
        f"""
        import json, hyperward
        v = hyperward.create_vm("{vm}", generation=2, memory_mb=512)
        a = hyperward.create_switch("{sw_a}")
        b = hyperward.create_switch("{sw_b}")
        nic = hyperward.add_nic(v.id, name="nic-a", switch=a)
        print(json.dumps({{"vm": str(v.id), "a": str(a.id), "b": str(b.id), "mac": nic.mac_address}}))
        """,
    )
    assert (
        _ps_json(f"(Get-VMSwitch -Id '{out['a']}').SwitchType.ToString()") == "Private"
    )
    assert (
        sorted(
            _ps_json("@(Get-NetAdapter -IncludeHidden | ForEach-Object { $_.Name })")
            or []
        )
        == before
    )
    nics = _ps_json(
        f"@(Get-VM -Id '{out['vm']}' | Get-VMNetworkAdapter | ForEach-Object {{ [pscustomobject]@{{ Name=$_.Name; Switch=$_.SwitchName; Mac=$_.MacAddress }} }})"
    )
    assert [(n["Name"], n["Switch"]) for n in nics] == [("nic-a", sw_a)]
    assert (out["mac"] or "").replace("-", "").replace(":", "").upper() == nics[0][
        "Mac"
    ].replace("-", "").replace(":", "").upper()
    child(
        scratch,
        f"""
        import hyperward
        nic = hyperward.list_nics("{out["vm"]}")[0]
        hyperward.connect_nic("{out["vm"]}", nic, "{out["b"]}")
        """,
    )
    assert (
        _ps_json(f"(Get-VM -Id '{out['vm']}' | Get-VMNetworkAdapter).SwitchName")
        == sw_b
    )
    child(
        scratch,
        f"import hyperward; hyperward.disconnect_nic('{out['vm']}', hyperward.list_nics('{out['vm']}')[0])",
    )
    assert (
        _ps_json(f"(Get-VM -Id '{out['vm']}' | Get-VMNetworkAdapter).SwitchName")
        is None
    )
    child(
        scratch,
        f"import hyperward; hyperward.remove_nic('{out['vm']}', hyperward.list_nics('{out['vm']}')[0])",
    )
    assert not _ps_json(f"@(Get-VM -Id '{out['vm']}' | Get-VMNetworkAdapter)")
    child(
        scratch,
        f"import hyperward; hyperward.delete_switch('{out['a']}'); hyperward.delete_switch('{out['b']}')",
    )
    assert not _ps_json(
        f"@(Get-VMSwitch | Where-Object {{ $_.Name -in '{sw_a}','{sw_b}' }})"
    )


def test_modify_vm_each_field_while_off(scratch: pathlib.Path) -> None:
    vm = name("mod")
    out = child(
        scratch,
        f"""
        import json, hyperward
        v = hyperward.create_vm("{vm}", generation=2, memory_mb=512, processors=2, secure_boot=True)
        s = hyperward.modify_vm(v.id, memory_mb=768)
        s = hyperward.modify_vm(v.id, processors=1)
        s = hyperward.modify_vm(v.id, secure_boot=False)
        s = hyperward.modify_vm(v.id, enhanced_session_transport="hvsocket")
        print(json.dumps({{"id": str(v.id), "memory": s.memory_mb, "cpus": s.processor_count, "sb": s.secure_boot}}))
        """,
    )
    o = vm_oracle(out["id"])
    assert (
        o["MemoryMB"],
        o["Processors"],
        o["SecureBoot"],
        o["Transport"].lower(),
    ) == (768, 1, "Off", "hvsocket")
    assert (out["memory"], out["cpus"], out["sb"]) == (768, 1, False)


@pytest.mark.skipif(
    not os.environ.get("HYPERWARD_REAL_HYPERV_HOST"),
    reason="set HYPERWARD_REAL_HYPERV_HOST=1 to flip the host's enhanced session mode (it is put back)",
)
def test_host_enhanced_session_mode_roundtrip(scratch: pathlib.Path) -> None:
    original = _ps_json("[bool](Get-VMHost).EnableEnhancedSessionMode")
    try:
        out = child(
            scratch,
            f"""
            import json, hyperward
            h = hyperward.set_enhanced_session_mode({not original})
            print(json.dumps(h.enhanced_session_mode))
            """,
        )
        assert out is (not original)
        assert _ps_json("[bool](Get-VMHost).EnableEnhancedSessionMode") is (
            not original
        )
    finally:
        _ps(f"Set-VMHost -EnableEnhancedSessionMode ${str(bool(original)).lower()}")
    assert _ps_json("[bool](Get-VMHost).EnableEnhancedSessionMode") is original


def test_export_then_import(scratch: pathlib.Path) -> None:
    vm, target = name("exp"), scratch / "export-t"
    out = child(
        scratch,
        f"""
        import json, hyperward
        from hyperward import HyperWardError
        v = hyperward.create_vm("{vm}", generation=2, memory_mb=512)
        hyperward.attach_disk(v.id, r"{scratch / "disk-exp.vhdx"}", create_size_gb=1)
        info = hyperward.export_vm(v.id, r"{target}")
        print(json.dumps({{"id": str(v.id), "dir": info.directory}}))
        """,
    )
    files = sorted(str(p.relative_to(target)) for p in target.rglob("*") if p.is_file())
    assert any(f.lower().endswith(".vhdx") for f in files), files
    definitions = [f for f in files if f.lower().endswith((".vmcx", ".xml", ".exp"))]
    assert definitions, files
    imported = child(
        scratch,
        f"""
        import json, hyperward
        from hyperward import HyperWardError
        try:
            v = hyperward.import_vm(r"{target / definitions[0]}")
            print(json.dumps({{"code": "OK", "id": str(v.id), "name": v.name}}))
        except HyperWardError as e:
            print(json.dumps({{"code": e.code.name, "message": e.message}}))
        """,
    )
    if imported["code"] == "NOT_IMPLEMENTED":
        pytest.skip(
            "import is NOT_IMPLEMENTED on the real backend until ImportSystemDefinition is captured"
        )
    assert imported["code"] == "OK", imported
    assert imported["id"] != out["id"]
    assert vm_oracle(imported["id"])["State"] == "Off"


def test_delete_vm_states_and_leftovers(scratch: pathlib.Path) -> None:
    vm = name("del")
    disk = scratch / "disk-del.vhdx"
    out = child(
        scratch,
        f"""
        import json, hyperward
        from hyperward import HyperWardError, PowerAction
        def code(fn):
            try:
                fn()
            except HyperWardError as e:
                return e.code.name
            return "OK"
        v = hyperward.create_vm("{vm}", generation=2, memory_mb=512)
        hyperward.attach_disk(v.id, r"{disk}", create_size_gb=1)
        hyperward.create_checkpoint(v.id, "{PREFIX}cp")
        r = {{}}
        hyperward.power(v.id, PowerAction.START)
        r["running"] = code(lambda: hyperward.delete_vm(v.id, confirm_name="{vm}"))
        hyperward.power(v.id, PowerAction.PAUSE)
        r["paused"] = code(lambda: hyperward.delete_vm(v.id, confirm_name="{vm}"))
        hyperward.power(v.id, PowerAction.TURN_OFF)
        r["wrong_name"] = code(lambda: hyperward.delete_vm(v.id, confirm_name="{vm}".upper()))
        r["id"] = str(v.id)
        print(json.dumps(r))
        """,
    )
    assert (out["running"], out["paused"], out["wrong_name"]) == (
        "INVALID_STATE",
        "INVALID_STATE",
        "INVALID_ARGUMENT",
    )
    assert _ps_json(f"@(Get-VM -Id '{out['id']}')"), (
        "the VM must remain after refused deletes"
    )
    child(
        scratch,
        f"import hyperward; hyperward.delete_vm('{out['id']}', confirm_name='{vm}')",
    )
    assert not _ps_json(f"@(Get-VM -Id '{out['id']}' -ErrorAction SilentlyContinue)")
    assert disk.exists(), "delete_vm must not delete disk files"
