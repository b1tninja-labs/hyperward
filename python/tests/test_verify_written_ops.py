"""The pure helpers and the dry run of scripts/verify_written_ops.py. Nothing here needs Hyper-V."""

from __future__ import annotations

import importlib.util
import json
import pathlib
import subprocess
import sys

import pytest

SCRIPT = (
    pathlib.Path(__file__).resolve().parents[2] / "scripts" / "verify_written_ops.py"
)
_spec = importlib.util.spec_from_file_location("verify_written_ops", SCRIPT)
assert _spec and _spec.loader
vwo = importlib.util.module_from_spec(_spec)
sys.modules["verify_written_ops"] = vwo
_spec.loader.exec_module(vwo)

GUID = "1b3f0a54-9a4c-4d2e-8f10-0123456789ab"


def test_prefix_is_per_run_and_ownership_is_exact() -> None:
    rid = vwo.new_run_id()
    assert vwo.valid_run_id(rid)
    assert rid != vwo.new_run_id()
    assert vwo.run_prefix("deadbeef") == "hw-wo-deadbeef-"
    assert vwo.is_owned("hw-wo-deadbeef-int", "deadbeef")
    assert not vwo.is_owned("hw-wo-cafebabe-int", "deadbeef")
    assert not vwo.is_owned("hw-prov-deadbeef-int", "deadbeef")
    assert not vwo.is_owned("web01", "deadbeef")


def test_catalog_parse_matches_the_real_table() -> None:
    statuses = vwo.load_op_statuses()
    assert statuses["list_vms"] == "verified"
    assert statuses["import_vm"] == "verified"
    assert statuses["subscribe"] == "written"
    assert statuses["modify_vm"] == "written"


def test_every_covered_operation_exists_in_the_catalog() -> None:
    statuses = vwo.load_op_statuses()
    assert set(vwo.covered_ops()) <= set(statuses)


def test_the_harness_covers_what_the_task_names() -> None:
    covered = set(vwo.covered_ops())
    assert {
        "create_vswitch",
        "create_vhd",
        "import_vm",
        "modify_vm",
        "get_thumbnail",
        "subscribe",
    } <= covered


def test_the_network_boot_steps_cover_their_operations() -> None:
    assert [vwo.STEP_BY_ID[i].covers for i in ("X11", "X12")] == [("modify_vm",)] * 2
    assert "add_vm_nic" in vwo.STEP_BY_ID["X13"].covers
    assert vwo.STEP_BY_ID["X14"].covers == ()
    assert all(not vwo.STEP_BY_ID[i].needs for i in ("X11", "X12", "X13", "X14"))


def test_a_boot_order_request_keeps_the_unnamed_devices_in_order() -> None:
    start = ["floppy", "cd", "ide", "pxe"]
    first = vwo.merged_boot_order(start, ["pxe"])
    assert first == ["pxe", "floppy", "cd", "ide"]
    assert vwo.merged_boot_order(first, ["cd", "ide"]) == ["cd", "ide", "pxe", "floppy"]
    assert [vwo.BOOT_CODES[d] for d in first] == [3, 0, 1, 2]


def test_parse_op_statuses_on_a_snippet() -> None:
    text = 'new("a", Tier.Read, false, OpStatus.Written),\nnew("b_c", null, true, OpStatus.Verified) { ExpectState = true },\nnew("d", Tier.Read, false, OpStatus.NotImplemented, "x"),'
    assert vwo.parse_op_statuses(text) == {
        "a": "written",
        "b_c": "verified",
        "d": "not_implemented",
    }


def _all(status: str) -> dict[str, str]:
    return {s.id: status for s in vwo.STEPS}


def _unflipped() -> dict[str, str]:
    """Every covered operation as `written`, so the flip rules are tested whatever the real table says by now."""
    return dict.fromkeys(vwo.covered_ops(), "written")


def test_nothing_flips_when_everything_is_skipped() -> None:
    flip = vwo.classify(_all(vwo.SKIP), _unflipped(), True)
    assert {e["verdict"] for e in flip.values()} == {"not_yet"}


def test_all_pass_and_clean_flips_every_covered_written_operation() -> None:
    statuses = _unflipped()
    flip = vwo.classify(_all(vwo.PASS), statuses, True)
    assert {op for op, e in flip.items() if e["verdict"] == "flip"} == {
        op for op in vwo.covered_ops() if statuses[op] == "written"
    }
    assert flip["modify_vm"]["also_needs"]


def test_unclean_cleanup_holds_every_flip_back() -> None:
    for clean in (False, None):
        flip = vwo.classify(_all(vwo.PASS), _unflipped(), clean)
        assert not [op for op, e in flip.items() if e["verdict"] == "flip"]
        assert {e["verdict"] for e in flip.values()} == {"hold"}


def test_skipped_external_leaves_create_vswitch_partial_but_not_import() -> None:
    steps = _all(vwo.PASS)
    steps["X02"] = vwo.SKIP
    flip = vwo.classify(steps, _unflipped(), True)
    assert flip["create_vswitch"]["verdict"] == "partial"
    assert flip["import_vm"]["verdict"] == "flip"
    assert flip["list_vswitches"]["verdict"] == "flip"


def test_skipped_template_leaves_modify_vm_partial() -> None:
    steps = _all(vwo.PASS)
    steps["X06"] = vwo.SKIP
    assert vwo.classify(steps, _unflipped(), True)["modify_vm"]["verdict"] == "partial"


def test_a_failure_blocks_only_what_it_covers() -> None:
    steps = _all(vwo.PASS)
    steps["X07"] = vwo.FAIL
    flip = vwo.classify(steps, _unflipped(), True)
    assert flip["get_thumbnail"]["verdict"] == "blocked"
    assert flip["subscribe"]["verdict"] == "flip"
    assert "BLOCKED: get_thumbnail" in "\n".join(vwo.render_flip_report(flip))


def test_verified_operations_are_never_offered() -> None:
    flip = vwo.classify(_all(vwo.PASS), {**_unflipped(), "subscribe": "verified"}, True)
    assert "subscribe" not in flip


def test_png_info_reads_the_header() -> None:
    header = (
        vwo.PNG_SIGNATURE
        + b"\x00\x00\x00\rIHDR"
        + (320).to_bytes(4, "big")
        + (240).to_bytes(4, "big")
    )
    assert vwo.png_info(header) == (320, 240)
    assert vwo.png_info(b"not a png at all, not even close") is None
    assert vwo.png_info(b"") is None


def test_state_events_are_matched_by_vm_and_state() -> None:
    events = [
        {"event": "vm", "seq": 1, "change": "added", "vm": GUID, "state": "Off"},
        {
            "event": "vm",
            "seq": 2,
            "change": "state",
            "vm": "other",
            "state": "Running",
            "previous": "Off",
        },
        {
            "event": "vm",
            "seq": 3,
            "change": "state",
            "vm": GUID.upper(),
            "state": "Running",
            "previous": "Off",
        },
    ]
    assert vwo.find_state_event(events, GUID, "Running")["seq"] == 3
    assert vwo.find_state_event(events, GUID, "Off") is None
    assert vwo.snapshot_has([{"id": GUID.upper()}], GUID)
    assert not vwo.snapshot_has([], GUID)


def test_new_adapters_finds_only_the_switch_s_own() -> None:
    before = ["Ethernet", "vEthernet (Default Switch)"]
    after = [*before, "vEthernet (hw-wo-deadbeef-int)", "vEthernet (other-new)"]
    assert vwo.new_adapters(before, after, "hw-wo-deadbeef-int") == [
        "vEthernet (hw-wo-deadbeef-int)"
    ]


def test_policy_environment_is_scratch_only_and_external_only_when_named() -> None:
    plain = vwo.policy_environment("C:\\s\\hw-wo-deadbeef", None, None)
    assert plain["HYPERWARD_POLICY_PATHS"] == "C:\\s\\hw-wo-deadbeef"
    assert plain["HYPERWARD_POLICY_SWITCHES"] == "private,internal"
    assert "allow_tpm=1" in plain["HYPERWARD_POLICY_LIMITS"]
    assert "HYPERWARD_SECURE_BOOT_TEMPLATES" not in plain
    ext = vwo.policy_environment("S", "Ethernet 2", ("microsoft-uefi-ca", GUID))
    assert (
        ext["HYPERWARD_POLICY_SWITCHES"]
        == "private,internal,external,adapter:Ethernet%202"
    )
    assert ext["HYPERWARD_SECURE_BOOT_TEMPLATES"] == f"microsoft-uefi-ca={GUID}"


def test_normalize_guid() -> None:
    assert vwo.normalize_guid("{" + GUID.upper() + "}") == GUID


def test_dry_run_creates_nothing_and_reports_skips(tmp_path: pathlib.Path) -> None:
    out = tmp_path / "r.json"
    done = subprocess.run(
        [sys.executable, "-I", str(SCRIPT), "--dry-run", "--results", str(out)],
        capture_output=True,
        text=True,
        check=False,
        env={"PATH": "", "SYSTEMROOT": "C:\\Windows"},
    )
    assert done.returncode == 0, done.stderr
    data = json.loads(out.read_text(encoding="utf-8"))
    assert data["counts"] == {"PASS": 0, "FAIL": 0, "SKIP": len(vwo.STEPS)}
    assert data["flip_ready"] == []
    assert any(line.startswith("SUMMARY ") for line in done.stdout.splitlines())
    assert list(tmp_path.iterdir()) == [out]


def test_the_runner_refuses_without_the_real_host_switch(
    tmp_path: pathlib.Path,
) -> None:
    done = subprocess.run(
        [sys.executable, "-I", str(SCRIPT), "--results", str(tmp_path / "r.json")],
        capture_output=True,
        text=True,
        check=False,
        env={"PATH": "", "SYSTEMROOT": "C:\\Windows"},
    )
    assert done.returncode == 2
    assert "HYPERWARD_REAL_HYPERV" in done.stderr


@pytest.mark.parametrize("bad", ["nope", "123"])
def test_a_bad_template_id_is_refused(bad: str) -> None:
    done = subprocess.run(
        [sys.executable, "-I", str(SCRIPT), "--dry-run", "--template-id", bad],
        capture_output=True,
        text=True,
        check=False,
    )
    assert done.returncode == 2
