"""scripts/lab/pxe_lab.py end to end against the in-memory backend (HYPERWARD_BACKEND=fake, which needs
HYPERWARD_TEST_HOOKS=1) and tests/lab/fake_pxeserve.py, a stub that speaks pxekit's pxeserve contract and opens no socket.

Nothing here touches Hyper-V, a host address, a firewall or a real boot file. The cases that run the script use the
published NativeAOT DLL (HYPERWARD_NATIVE_DLL, or python/hyperward/_bin built by scripts/publish-native.ps1) and skip
without it. Not part of the wheel.
"""

from __future__ import annotations

import hashlib
import importlib.util
import json
import os
import pathlib
import subprocess
import sys
import textwrap

import pytest

ROOT = pathlib.Path(__file__).resolve().parents[2]
SCRIPT = ROOT / "scripts" / "lab" / "pxe_lab.py"
STUB = pathlib.Path(__file__).resolve().parent / "fake_pxeserve.py"
_DEFAULT_DLL = ROOT / "python" / "hyperward" / "_bin" / "hyperward_native.dll"
DLL = os.environ.get("HYPERWARD_NATIVE_DLL") or (
    str(_DEFAULT_DLL) if _DEFAULT_DLL.is_file() else ""
)
needs_dll = pytest.mark.skipif(
    not DLL, reason="needs the NativeAOT DLL (scripts/publish-native.ps1)"
)

_spec = importlib.util.spec_from_file_location("pxe_lab", SCRIPT)
assert _spec and _spec.loader
pxe_lab = importlib.util.module_from_spec(_spec)
sys.modules["pxe_lab"] = pxe_lab
_spec.loader.exec_module(pxe_lab)

WORD = "HYPERWARD_LAB_I_HAVE_THE_OWNERS_WORD"
BIOS, UEFI = b"fake bios boot file", b"fake uefi boot file"


def lab_env(**extra: str) -> dict[str, str]:
    env = {
        k: v
        for k, v in os.environ.items()
        if not k.startswith(("HYPERWARD_", "FAKE_PXESERVE", "PXESERVE_"))
    }
    env.update(
        HYPERWARD_NATIVE_DLL=DLL,
        HYPERWARD_ALLOW_UNSAFE_DLL="1",
        HYPERWARD_TEST_HOOKS="1",
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,operate,provision,destructive",
        HYPERWARD_POLICY_SWITCHES="internal",
    )
    env.update(extra)
    return env


@pytest.fixture
def root(tmp_path: pathlib.Path) -> pathlib.Path:
    served = tmp_path / "root"
    served.mkdir()
    (served / "undionly.kpxe").write_bytes(BIOS)
    (served / "snponly.efi").write_bytes(UEFI)
    return served


def run_script(
    tmp_path: pathlib.Path,
    root: pathlib.Path,
    *args: str,
    env: dict[str, str] | None = None,
) -> subprocess.CompletedProcess[str]:
    run_dir = tmp_path / "run"
    base = [
        "--root",
        str(root),
        "--pxeserve",
        str(STUB),
        "--run-dir",
        str(run_dir),
        "--json",
    ]
    return subprocess.run(
        [sys.executable, str(SCRIPT), *base, *args],
        env=env or lab_env(), capture_output=True, text=True, timeout=120, check=False,
    )  # fmt: skip


def report_of(out: str) -> dict:
    line = next(line for line in out.splitlines() if line.startswith("REPORT "))
    return json.loads(line[len("REPORT ") :])


REAL = (
    "--execute",
    "--operator-steps-done",
    "--hold-seconds",
    "20",
    "--settle-seconds",
    "0",
    "--ready-timeout",
    "60",
    "--stop-timeout",
    "60",
)


# ---------------------------------------------------------------- pure helpers (no DLL)
def test_the_log_line_parser_reads_quoted_and_bare_values() -> None:
    row = pxe_lab.parse_log_line(
        'ts=2026-01-02T03:04:05.678Z proto=tftp peer="192.0.2.7:68" mac="aa:bb" file="a b.efi" decision=served reason="x \\"y\\""'
    )
    assert (
        row["proto"] == "tftp"
        and row["mac"] == "aa:bb"
        and row["file"] == "a b.efi"
        and row["reason"] == 'x "y"'
    )


def test_level_one_needs_an_offer_then_a_served_file_and_no_refusal_for_that_mac() -> (
    None
):
    a = pxe_lab.SCENARIOS["a"]
    good = 'proto=dhcp mac="m1" class="PXEClient" arch="0" decision=offered\nproto=tftp mac="m1" file="u.kpxe" decision=served\n'
    assert pxe_lab.evaluate_level1(good, a, "u.kpxe", True, True)["level1"] == "PASS"
    only_drop = 'proto=dhcp mac="m1" class="PXEClient" arch="9" decision=dropped reason="no entry"\n'
    res = pxe_lab.evaluate_level1(only_drop, a, "u.kpxe", True, True)
    assert (
        res["level1"] == "NEGATIVE"
        and "class=PXEClient arch=9" in res["observed_class_and_arch"]
    )
    refused = good + 'proto=tftp mac="m1" decision=refused\n'
    assert (
        pxe_lab.evaluate_level1(refused, a, "u.kpxe", True, True)["level1"]
        == "NEGATIVE"
    )
    assert (
        pxe_lab.evaluate_level1(good, a, "u.kpxe", False, True)["level1"] == "NEGATIVE"
    )
    assert (
        pxe_lab.evaluate_level1(good, a, "u.kpxe", True, False)["level1"] == "NEGATIVE"
    )
    # scenario C needs HTTP, not TFTP
    c = pxe_lab.SCENARIOS["c"]
    assert pxe_lab.evaluate_level1(good, c, "s.efi", True, True)["level1"] == "NEGATIVE"


def test_a_run_folder_inside_a_git_repository_is_found() -> None:
    assert pxe_lab.inside_git_repository(ROOT / "x" / "y") is not None
    assert (
        pxe_lab.inside_git_repository(
            pathlib.Path(os.environ.get("TEMP", "/tmp")) / "no-such-run"
        )
        is None
    )


# ---------------------------------------------------------------- the dry run
@needs_dll
def test_the_dry_run_prints_the_plan_and_the_operator_steps_and_changes_nothing(
    tmp_path: pathlib.Path, root: pathlib.Path
) -> None:
    done = run_script(tmp_path, root, "--scenarios", "a,b,c")
    assert done.returncode == 0, done.stdout + done.stderr
    out = done.stdout
    assert "DRY RUN" in out and "nothing was created" in out
    for needle in (
        "New-NetIPAddress",
        "New-NetFirewallRule",
        "Set-VMFirmware",
        "capture-hyperv.ps1",
        "vEthernet (pxelab_Internal)",
        "Remove-NetFirewallRule",
    ):
        assert needle in out
    assert "pxeserve --print-config, scenario C: ok" in out
    rep = report_of(out)
    assert rep["mutations"] == 0 and rep["mode"] == "dry-run"
    assert not (tmp_path / "run").exists()
    assert "Default Switch" not in out and "external" not in out.lower().replace(
        "never an external", ""
    )


@needs_dll
def test_the_dry_run_reports_what_it_could_not_check(tmp_path: pathlib.Path) -> None:
    done = subprocess.run(
        [sys.executable, str(SCRIPT), "--run-dir", str(tmp_path / "r")],
        env=lab_env(),
        capture_output=True,
        text=True,
        timeout=60,
        check=False,
    )
    assert done.returncode == 0, done.stdout
    assert "NOT CHECKED (no --root)" in done.stdout and "NOT MADE" in done.stdout


# ---------------------------------------------------------------- refusals: nothing is created
@needs_dll
def test_a_real_run_without_the_owners_word_is_refused(
    tmp_path: pathlib.Path, root: pathlib.Path
) -> None:
    done = run_script(tmp_path, root, *REAL)
    assert done.returncode == 2 and WORD in done.stdout
    assert report_of(done.stdout)["mutations"] == 0 and not (tmp_path / "run").exists()


@needs_dll
@pytest.mark.parametrize(
    ("extra", "needle"),
    [
        ({"HYPERWARD_VERIFY_TPM": "1"}, "TPM"),
        ({"HYPERWARD_POLICY_LIMITS": "allow_tpm=1"}, "TPM"),
        (
            {"HYPERWARD_POLICY_SWITCHES": "internal,external,adapter:Ethernet"},
            "external",
        ),
        ({"HYPERWARD_POLICY_SWITCHES": "private"}, "internal"),
        ({"HYPERWARD_POLICY": "read,operate,provision"}, "destructive"),
    ],
)
def test_a_real_run_is_refused_when_the_policy_or_environment_allows_a_tpm_or_an_external_switch(
    tmp_path: pathlib.Path, root: pathlib.Path, extra: dict[str, str], needle: str
) -> None:
    done = run_script(tmp_path, root, *REAL, env=lab_env(**{WORD: "1"}, **extra))
    assert done.returncode == 2 and needle in done.stdout, done.stdout
    assert report_of(done.stdout)["mutations"] == 0


@needs_dll
def test_a_run_folder_inside_a_repository_or_the_served_root_is_refused(
    tmp_path: pathlib.Path, root: pathlib.Path
) -> None:
    for bad in (ROOT / "pxe-run-should-not-exist", root / "run"):
        done = subprocess.run(
            [sys.executable, str(SCRIPT), "--root", str(root), "--run-dir", str(bad), *REAL[:1]],
            env=lab_env(**{WORD: "1"}), capture_output=True, text=True, timeout=60, check=False,
        )  # fmt: skip
        assert done.returncode == 2, done.stdout
        assert not bad.exists()


@needs_dll
def test_a_missing_boot_file_or_a_stub_that_rejects_the_config_is_refused(
    tmp_path: pathlib.Path, root: pathlib.Path
) -> None:
    (root / "snponly.efi").unlink()
    done = run_script(tmp_path, root, "--scenarios", "b")
    assert done.returncode == 2 and "snponly.efi" in done.stdout


def _in_process(code: str) -> list[str]:
    body = textwrap.dedent(
        f"""
        import importlib.util, sys
        spec = importlib.util.spec_from_file_location("pxe_lab", r"{SCRIPT}")
        m = importlib.util.module_from_spec(spec); sys.modules["pxe_lab"] = m; spec.loader.exec_module(m)
        import hyperward
        lib = hyperward.load()
        """
    ) + textwrap.dedent(code)
    done = subprocess.run(
        [sys.executable, "-c", body],
        env=lab_env(),
        capture_output=True,
        text=True,
        timeout=120,
        check=False,
    )
    assert done.returncode == 0, done.stdout + done.stderr
    return done.stdout.strip().splitlines()


@needs_dll
def test_an_existing_switch_or_vm_with_the_prefix_is_refused_and_left_alone(
    tmp_path: pathlib.Path, root: pathlib.Path
) -> None:
    out = _in_process(
        f"""
        import os
        os.environ["{WORD}"] = "1"
        hyperward.create_switch("pxelab", type="internal", lib=lib)
        base = ["--root", r"{root}", "--pxeserve", r"{STUB}", "--execute", "--operator-steps-done", "--run-dir", r"{tmp_path / "r1"}"]
        print(m.main(base))
        print([s.name for s in hyperward.list_switches(lib=lib)])
        """
    )
    assert "REFUSED" in "\n".join(out) and "2" in out
    assert "['pxelab']" in out[-1] and not (tmp_path / "r1").exists()
    out = _in_process(
        f"""
        import os
        os.environ["{WORD}"] = "1"
        hyperward.create_vm("pxelab-g1", generation=1, lib=lib)
        print(m.main(["--root", r"{root}", "--pxeserve", r"{STUB}", "--execute", "--operator-steps-done", "--run-dir", r"{tmp_path / "r2"}"]))
        print(sorted(v.name for v in lib.list_vms()))
        print([s.name for s in hyperward.list_switches(lib=lib)])
        """
    )
    assert "pxelab-g1" in out[-2] and out[-1] == "[]" and "2" in out


@needs_dll
def test_a_vm_the_run_did_not_create_on_the_switch_is_found() -> None:
    out = _in_process(
        """
        sw = hyperward.create_switch("other-sw", type="internal", lib=lib)
        mine = hyperward.create_vm("mine", generation=2, lib=lib)
        theirs = hyperward.create_vm("theirs", generation=2, lib=lib)
        hyperward.add_nic(mine.id, switch=sw, lib=lib)
        hyperward.add_nic(theirs.id, switch=sw, lib=lib)
        print(m.foreign_vms_on_switch(lib, sw.id, {str(mine.id)}))
        print(m.foreign_vms_on_switch(lib, sw.id, {str(mine.id), str(theirs.id)}))
        """
    )
    assert out == ["['theirs']", "[]"]


# ---------------------------------------------------------------- a whole real run against the in-memory backend
@needs_dll
def test_a_whole_run_of_all_three_scenarios_records_the_evidence_and_removes_only_what_it_made(
    tmp_path: pathlib.Path, root: pathlib.Path
) -> None:
    done = run_script(
        tmp_path, root, "--scenarios", "a,b,c", *REAL, env=lab_env(**{WORD: "1"})
    )
    assert done.returncode == 0, done.stdout + done.stderr
    rep = report_of(done.stdout)
    run = tmp_path / "run"
    assert rep["backend"].startswith("fake") and rep["mutations"] > 0
    for key in "abc":
        res = rep["scenarios"][key]["result"]
        assert res["level1"] == "PASS", res
        assert res["guest_mac"] == "00:15:5d:aa:00:01" and "level2" in res
        events = [
            json.loads(line)
            for line in (run / key / "events.jsonl").read_text().splitlines()
        ]
        assert [e["event"] for e in events] == ["ready", "stopped"]
        assert (
            rep["scenarios"][key]["stop"]["killed"] is False
            and rep["scenarios"][key]["stop"]["exit"] == 0
        )
        assert (run / key / "pxeserve.log").read_text().count("decision=") >= 2
        assert (run / key / "pxeserve.err").exists()
    # the hashes recorded are the files' hashes
    assert json.loads((run / "hashes.json").read_text()) == {
        "undionly.kpxe": hashlib.sha256(BIOS).hexdigest(),
        "snponly.efi": hashlib.sha256(UEFI).hexdigest(),
    }
    # the cleanup removed exactly the two VMs (B and C share one) and the switch, and the leftover check is empty
    cleanup = rep["cleanup"]
    assert (
        sorted(cleanup["deleted_vms"]) == ["pxelab-g1", "pxelab-g2"]
        and cleanup["deleted_switch"] == "pxelab"
    )
    assert (
        cleanup["leftovers"] == {"vms": [], "switches": []}
        and cleanup["clean"] is True
        and cleanup["errors"] == []
    )
    assert (run / "created.json").is_file() and (run / "report.json").is_file()
    assert rep["scenarios"]["c"]["ready"]["ports"]["http"] == 8080
    # nothing was written into the served root
    assert sorted(p.name for p in root.iterdir()) == ["snponly.efi", "undionly.kpxe"]


@needs_dll
def test_the_stop_file_method_stops_the_server(
    tmp_path: pathlib.Path, root: pathlib.Path
) -> None:
    done = run_script(
        tmp_path,
        root,
        "--scenarios",
        "a",
        "--stop-method",
        "file",
        *REAL,
        env=lab_env(**{WORD: "1"}),
    )
    assert done.returncode == 0, done.stdout
    stop = report_of(done.stdout)["scenarios"]["a"]["stop"]
    assert (
        stop["method"] == "file"
        and stop["killed"] is False
        and stop["stopped_event"]["reason"] == "stop_file"
    )


@needs_dll
def test_a_server_that_never_says_ready_is_killed_and_the_cleanup_still_runs(
    tmp_path: pathlib.Path, root: pathlib.Path
) -> None:
    done = run_script(
        tmp_path,
        root,
        "--scenarios",
        "a,b",
        *REAL[:2],
        "--ready-timeout",
        "1",
        env=lab_env(**{WORD: "1", "FAKE_PXESERVE": "no_ready"}),
    )
    assert done.returncode == 1, done.stdout
    rep = report_of(done.stdout)
    assert all("no 'ready' line" in e["error"] for e in rep["scenarios"].values())
    assert rep["cleanup"]["clean"] is True and rep["cleanup"]["leftovers"] == {
        "vms": [],
        "switches": [],
    }


@needs_dll
def test_a_bind_failure_is_reported_with_its_kind_and_exit_code(
    tmp_path: pathlib.Path, root: pathlib.Path
) -> None:
    done = run_script(
        tmp_path,
        root,
        "--scenarios",
        "a",
        *REAL,
        env=lab_env(**{WORD: "1", "FAKE_PXESERVE": "bind_fail"}),
    )
    assert done.returncode == 1
    assert "kind=bind exit=3" in report_of(done.stdout)["scenarios"]["a"]["error"]


@needs_dll
def test_a_server_that_ignores_quit_is_killed_after_the_stop_timeout_and_that_is_recorded(
    tmp_path: pathlib.Path, root: pathlib.Path
) -> None:
    args = [*REAL[:-2], "--stop-timeout", "1"]
    done = run_script(
        tmp_path,
        root,
        "--scenarios",
        "a",
        *args,
        env=lab_env(**{WORD: "1", "FAKE_PXESERVE": "ignore_quit"}),
    )
    assert done.returncode == 0, done.stdout
    entry = report_of(done.stdout)["scenarios"]["a"]
    assert entry["stop"]["killed"] is True and entry["result"]["level1"] == "PASS"


@needs_dll
def test_a_silent_guest_is_a_negative_result_not_an_error(
    tmp_path: pathlib.Path, root: pathlib.Path
) -> None:
    done = run_script(
        tmp_path, root, "--scenarios", "b", "--execute", "--operator-steps-done", "--hold-seconds", "1", "--settle-seconds", "0",
        env=lab_env(**{WORD: "1", "FAKE_PXESERVE": "silent"}),
    )  # fmt: skip
    assert done.returncode == 0, done.stdout
    res = report_of(done.stdout)["scenarios"]["b"]["result"]
    assert res["level1"] == "NEGATIVE" and any(
        "no DHCP offer" in r for r in res["reasons"]
    )


@needs_dll
def test_a_refused_line_for_the_guest_means_no_level_one_pass(
    tmp_path: pathlib.Path, root: pathlib.Path
) -> None:
    done = run_script(
        tmp_path,
        root,
        "--scenarios",
        "a",
        *REAL,
        env=lab_env(**{WORD: "1", "FAKE_PXESERVE": "refuse"}),
    )
    assert done.returncode == 0
    assert report_of(done.stdout)["scenarios"]["a"]["result"]["level1"] == "NEGATIVE"


# ---------------------------------------------------------------- level 2: the marker on the console screenshot
def _ocr_tool(tmp_path: pathlib.Path, body: str) -> str:
    tool = tmp_path / "fake_ocr.py"
    tool.write_text(
        "import sys\nassert sys.argv[-1].endswith('.png')\n" + body, encoding="utf-8"
    )
    return str(tool)


def _png(tmp_path: pathlib.Path) -> pathlib.Path:
    png = tmp_path / "console.png"
    png.write_bytes(b"\x89PNG not a real image")
    return png


def test_level_two_is_skipped_without_an_ocr_command(tmp_path: pathlib.Path) -> None:
    res = pxe_lab.evaluate_level2(_png(tmp_path), pxe_lab.SCENARIOS["a"], None)
    assert res["level2"] == "SKIPPED" and res["marker"] == "PXEKIT-NBP-BIOS-OK"


def test_level_two_looks_for_the_marker_of_the_scenarios_firmware(
    tmp_path: pathlib.Path,
) -> None:
    png = _png(tmp_path)
    ocr = _ocr_tool(tmp_path, "print('boot\\npxekit-nbp-\\nUEFI-ok  done')\n")
    uefi = pxe_lab.evaluate_level2(png, pxe_lab.SCENARIOS["b"], ocr)
    assert uefi["level2"] == "PASS" and uefi["marker"] == "PXEKIT-NBP-UEFI-OK"
    # the UEFI marker is not the BIOS scenario's marker
    assert pxe_lab.evaluate_level2(png, pxe_lab.SCENARIOS["a"], ocr)["level2"] == (
        "NEGATIVE"
    )


def test_level_two_errors_when_there_is_nothing_to_read_or_the_tool_fails(
    tmp_path: pathlib.Path,
) -> None:
    a = pxe_lab.SCENARIOS["a"]
    ocr = _ocr_tool(tmp_path, "print('PXEKIT-NBP-BIOS-OK')\n")
    assert pxe_lab.evaluate_level2(None, a, ocr)["level2"] == "ERROR"
    assert pxe_lab.evaluate_level2(tmp_path / "gone.png", a, ocr)["level2"] == "ERROR"
    failing = _ocr_tool(tmp_path, "print('PXEKIT-NBP-BIOS-OK')\nsys.exit(3)\n")
    res = pxe_lab.evaluate_level2(_png(tmp_path), a, failing)
    assert res["level2"] == "ERROR" and "exited 3" in res["detail"]
    missing = str(tmp_path / "no-such-tool.exe")
    assert pxe_lab.evaluate_level2(_png(tmp_path), a, missing)["level2"] == "ERROR"


def test_the_marker_ocr_option_is_parsed_and_defaults_to_unset(
    tmp_path: pathlib.Path,
) -> None:
    base = ["--root", str(tmp_path), "--run-dir", str(tmp_path / "r")]
    assert pxe_lab.build_options(base).marker_ocr is None
    assert pxe_lab.build_options([*base, "--marker-ocr", "tool.py"]).marker_ocr == (
        "tool.py"
    )


def test_the_static_mac_option_is_parsed_and_refused_when_malformed(
    tmp_path: pathlib.Path,
) -> None:
    base = ["--root", str(tmp_path), "--run-dir", str(tmp_path / "r")]
    assert pxe_lab.build_options(base).static_mac is None
    for text in ("00:15:5d:aa:00:02", "00-15-5D-AA-00-02", "00155daa0002"):
        got = pxe_lab.build_options([*base, "--static-mac", text, "--scenarios", "b"])
        assert got.static_mac == "00155DAA0002"
    for bad in (
        "",
        "00:15:5d:aa:00",
        "00:15-5d:aa:00:02",
        "zz155daa0002",
        "000000000000",
        "01:15:5d:aa:00:02",
    ):
        with pytest.raises(pxe_lab.Refused):
            pxe_lab.build_options([*base, "--static-mac", bad, "--scenarios", "b"])
    with pytest.raises(pxe_lab.Refused):
        pxe_lab.build_options(
            [*base, "--static-mac", "00155daa0002"]
        )  # a and b: two VMs


def test_level_one_with_a_static_mac_looks_only_at_that_mac() -> None:
    a = pxe_lab.SCENARIOS["a"]
    log = (
        'proto=dhcp mac="00:15:5d:aa:00:09" class="PXEClient" arch="0" decision=offered\n'
        'proto=tftp mac="00:15:5d:aa:00:09" file="u.kpxe" decision=served\n'
    )
    assert pxe_lab.evaluate_level1(log, a, "u.kpxe", True, True)["level1"] == "PASS"
    res = pxe_lab.evaluate_level1(log, a, "u.kpxe", True, True, "00155DAA0001")
    assert res["level1"] == "NEGATIVE"
    res = pxe_lab.evaluate_level1(log, a, "u.kpxe", True, True, "00155DAA0009")
    assert res["level1"] == "PASS" and res["static_mac_used_for_lookup"]


def test_level_one_with_a_static_mac_keeps_the_tftp_lines_that_name_no_mac() -> None:
    # The real shape of pxeserve's log (run 9, 2026-12-16): DHCP lines name the MAC, TFTP lines say `mac=-`.
    b = pxe_lab.SCENARIOS["b"]
    log = (
        'proto=dhcp peer="0.0.0.0:68" mac="00:15:5d:aa:77:01" class="PXEClient:Arch:00007:UNDI:003000" arch="7" decision=offered reason="OFFER"\n'
        'proto=dhcp peer="0.0.0.0:68" mac="00:15:5d:aa:77:99" class="PXEClient:Arch:00007:UNDI:003000" arch="7" decision=offered reason="OFFER"\n'
        'proto=tftp peer="192.168.77.100:1391" mac=- xid=- class=- arch=- decision=served reason="snponly.efi (1536 bytes)"\n'
    )
    res = pxe_lab.evaluate_level1(log, b, "snponly.efi", True, True, "00155DAA7701")
    assert res["level1"] == "PASS", res
    assert res["guest_mac"] == "00155DAA7701"
    # The other guest's offer is not counted: with only that offer on the wire the static MAC was never offered one.
    only_other = log.splitlines()[1] + "\n" + log.splitlines()[2] + "\n"
    res = pxe_lab.evaluate_level1(
        only_other, b, "snponly.efi", True, True, "00155DAA7701"
    )
    assert res["level1"] == "NEGATIVE"


def test_level_one_with_a_static_mac_counts_refused_and_dropped_lines_for_it() -> None:
    b = pxe_lab.SCENARIOS["b"]
    ok = (
        'proto=dhcp mac="00:15:5d:aa:77:01" class="PXEClient" arch="7" decision=offered\n'
        'proto=tftp mac=- decision=served reason="f.efi (1 bytes)"\n'
    )
    assert (
        pxe_lab.evaluate_level1(ok, b, "f.efi", True, True, "00155DAA7701")["level1"]
        == "PASS"
    )
    for bad in ("refused", "dropped"):
        log = (
            ok
            + f'proto=dhcp mac="00:15:5d:aa:77:01" class="PXEClient" arch="7" decision={bad}\n'
        )
        res = pxe_lab.evaluate_level1(log, b, "f.efi", True, True, "00155DAA7701")
        assert res["level1"] == "NEGATIVE", bad
    # a line whose MAC is not the guest's (here a broadcast chaddr) is another client's and must not count as an offer
    other = (
        'proto=dhcp mac="ff:ff:ff:ff:ff:ff" class="PXEClient" arch="7" decision=offered\n'
        'proto=tftp mac=- decision=served reason="f.efi (1 bytes)"\n'
    )
    assert (
        pxe_lab.evaluate_level1(other, b, "f.efi", True, True, "00155DAA7701")["level1"]
        == "NEGATIVE"
    )


def test_the_dry_run_prints_the_static_mac_option(
    tmp_path: pathlib.Path, root: pathlib.Path
) -> None:
    done = run_script(
        tmp_path, root, "--scenarios", "b", "--static-mac", "00:15:5d:aa:00:01"
    )
    assert done.returncode == 0, done.stdout + done.stderr
    assert "static MAC      00155DAA0001" in done.stdout
    rep = report_of(done.stdout)
    assert rep["mutations"] == 0 and rep["static_mac_requested"] == "00155DAA0001"


def test_an_invalid_static_mac_is_refused_before_anything_runs(
    tmp_path: pathlib.Path, root: pathlib.Path
) -> None:
    done = run_script(
        tmp_path, root, "--scenarios", "b", "--static-mac", "01:15:5d:aa:00:01", *REAL,
        env=lab_env(**{WORD: "1"}),
    )  # fmt: skip
    assert done.returncode == 2 and "REFUSED" in done.stdout
    assert not (tmp_path / "run").exists()


@needs_dll
def test_a_whole_run_with_a_static_mac_records_that_it_read_back_equal(
    tmp_path: pathlib.Path, root: pathlib.Path
) -> None:
    done = run_script(
        tmp_path, root, "--scenarios", "b,c", "--static-mac", "00:15:5d:aa:00:01", *REAL,
        env=lab_env(**{WORD: "1"}),
    )  # fmt: skip
    assert done.returncode == 0, done.stdout + done.stderr
    rep = report_of(done.stdout)
    assert rep["static_mac_requested"] == "00155DAA0001"
    assert rep["static_mac_matches"] is True
    assert list(rep["static_mac_read_back"]) == ["b"]
    for key in "bc":
        res = rep["scenarios"][key]["result"]
        assert (
            res["level1"] == "PASS"
            and res["static_mac_used_for_lookup"] == "00155DAA0001"
        )
