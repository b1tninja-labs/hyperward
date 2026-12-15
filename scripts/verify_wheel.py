"""Checks a built hyperward wheel the way a user meets it. Driven by verify-wheel.ps1.

    verify_wheel.py inspect WHEEL          what the wheel declares and contains (standard library only)
    verify_wheel.py import                 import hyperward from the installed wheel, fake backend, read policy
    verify_wheel.py mcp DOCS_MCP_MD        start hyperward-mcp, initialize, tools/list, compare with docs/mcp.md

`import` and `mcp` run inside the scratch venv the wheel was installed into, with HYPERWARD_NATIVE_DLL unset.
"""

from __future__ import annotations

import json
import os
import pathlib
import re
import subprocess
import sys
import zipfile
from email.parser import Parser


def fail(message: str) -> None:
    print(f"FAIL: {message}")
    raise SystemExit(1)


def ok(message: str) -> None:
    print(f"ok:   {message}")


def inspect(wheel: pathlib.Path) -> None:
    name = wheel.name
    if not name.endswith("-py3-none-win_amd64.whl"):
        fail(f"wheel name {name} is not tagged py3-none-win_amd64 (a Windows DLL inside a py3-none-any wheel installs everywhere)")
    ok(f"platform tag: {name}")
    with zipfile.ZipFile(wheel) as zf:
        names = zf.namelist()
        dist = next(n.split("/")[0] for n in names if n.endswith("/METADATA"))
        metadata = Parser().parsestr(zf.read(f"{dist}/METADATA").decode("utf-8"))
        wheel_meta = Parser().parsestr(zf.read(f"{dist}/WHEEL").decode("utf-8"))
        entry_points = zf.read(f"{dist}/entry_points.txt").decode("utf-8")
        license_name = f"{dist}/licenses/LICENSE"
        shipped_license = zf.read(license_name) if license_name in names else None
        dll = zf.getinfo("hyperward/_bin/hyperward_native.dll") if "hyperward/_bin/hyperward_native.dll" in names else None
    if wheel_meta["Root-Is-Purelib"] != "false":
        fail("Root-Is-Purelib is not false")
    if wheel_meta["Tag"] != "py3-none-win_amd64":
        fail(f"WHEEL Tag is {wheel_meta['Tag']}")
    ok("WHEEL: Root-Is-Purelib false, Tag py3-none-win_amd64")
    if metadata["Requires-Python"] != ">=3.12":
        fail(f"Requires-Python is {metadata['Requires-Python']}, expected >=3.12")
    classifiers = metadata.get_all("Classifier") or []
    if "Operating System :: Microsoft :: Windows" not in classifiers:
        fail(f"classifiers lack the Windows OS entry: {classifiers}")
    ok(f"Requires-Python {metadata['Requires-Python']}; {len(classifiers)} classifiers")
    stray = [n for n in names if n.endswith(".pyc") or "__pycache__" in n or n.startswith(("tests/", "hyperward/tests/"))]
    if stray:
        fail(f"the wheel carries dev-tree files: {stray}")
    ok("no tests or bytecode in the wheel")
    if dll is None or dll.file_size < 1_000_000:
        fail("hyperward/_bin/hyperward_native.dll is missing or implausibly small")
    ok(f"DLL included ({dll.file_size} bytes)")
    if "hyperward-mcp = hyperward.mcp_launcher:main" not in entry_points:
        fail("console script hyperward-mcp is not declared")
    ok("console script hyperward-mcp = hyperward.mcp_launcher:main")
    extras = set(metadata.get_all("Provides-Extra") or [])
    if not {"mcp", "dev"} <= extras:
        fail(f"extras are {sorted(extras)}, expected mcp and dev")
    requires = metadata.get_all("Requires-Dist") or []
    mcp_req = [r for r in requires if "extra == 'mcp'" in r]
    if not any(r.startswith("mcp") and "<3" in r and ">=2" in r for r in mcp_req):
        fail(f"mcp extra requirement is {mcp_req}")
    if any("extra" not in r for r in requires):
        fail(f"the base install has runtime requirements {requires}; the binding is meant to need none")
    ok(f"extras {sorted(extras)}; mcp requires {mcp_req}")
    if not metadata.get_payload() or "Python binding for hyperward" not in metadata.get_payload():
        fail("README is not the long description")
    ok("README is the long description")
    if not any("py.typed" in n for n in names):
        fail("py.typed is missing")
    ok("py.typed included")
    if metadata["License-Expression"] != "MIT":
        fail(f"License-Expression is {metadata['License-Expression']}, expected MIT")
    if shipped_license is None:
        fail(f"{dist}/licenses/LICENSE is missing")
    root_license = pathlib.Path(__file__).resolve().parent.parent / "LICENSE"
    if shipped_license.splitlines() != root_license.read_bytes().splitlines():
        fail("the wheel's LICENSE differs from the repository's; copy LICENSE to python/LICENSE")
    ok("License-Expression MIT, and the repository's LICENSE is in the wheel")
    for n in names:
        print(f"      {n}")


def _scratch_env() -> dict[str, str]:
    env = {k: v for k, v in os.environ.items() if k != "HYPERWARD_NATIVE_DLL"}
    env["HYPERWARD_BACKEND"] = "fake"
    env["HYPERWARD_TEST_HOOKS"] = "1"
    env["HYPERWARD_POLICY"] = "read"
    env.pop("HYPERWARD_BROKER_PIPE", None)
    return env


def import_check() -> None:
    import hyperward

    # The package must come from the installed wheel, not a source checkout on the path.
    path = pathlib.Path(hyperward.__file__).resolve()
    if "site-packages" not in path.parts:
        fail(f"hyperward was imported from {path}, not from site-packages")
    vms = hyperward.list_vms()
    if len(vms) != 1 or vms[0].name != "fake-vm":
        fail(f"list_vms returned {vms}")
    ok(f"import hyperward from {path.parent}; list_vms() -> {[v.name for v in vms]}")


def expected_tools(docs: pathlib.Path, tiers: set[str]) -> set[str]:
    """Tool names from the table in docs/mcp.md whose tier is one of `tiers`."""
    names: set[str] = set()
    for line in docs.read_text(encoding="utf-8").splitlines():
        cells = [c.strip() for c in line.strip().strip("|").split("|")]
        if line.startswith("|") and len(cells) >= 2 and cells[1] in tiers:
            names.update(re.findall(r"`([a-z_]+)`", cells[0]))
    return names


def mcp_check(docs: pathlib.Path) -> None:
    exe = pathlib.Path(sys.executable).parent / "hyperward-mcp.exe"
    if not exe.is_file():
        fail(f"{exe} does not exist; the console script was not installed")
    proc = subprocess.Popen(
        [str(exe)], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=_scratch_env(), text=True, encoding="utf-8"
    )

    def send(message: dict) -> None:
        proc.stdin.write(json.dumps(message) + "\n")
        proc.stdin.flush()

    def receive(want_id: int) -> dict:
        while True:
            line = proc.stdout.readline()
            if not line:
                fail(f"hyperward-mcp closed stdout; stderr: {proc.stderr.read()}")
            message = json.loads(line)
            if message.get("id") == want_id:
                return message

    try:
        send(
            {
                "jsonrpc": "2.0",
                "id": 1,
                "method": "initialize",
                "params": {
                    "protocolVersion": "2025-06-18",
                    "capabilities": {},
                    "clientInfo": {"name": "verify-wheel", "version": "0"},
                },
            }
        )
        init = receive(1)
        if "result" not in init:
            fail(f"initialize failed: {init}")
        ok(f"initialize: server {init['result'].get('serverInfo')}, protocol {init['result'].get('protocolVersion')}")
        send({"jsonrpc": "2.0", "method": "notifications/initialized"})
        send({"jsonrpc": "2.0", "id": 2, "method": "tools/list"})
        listed = receive(2)
        tools = {t["name"] for t in listed["result"]["tools"]}
    finally:
        proc.stdin.close()
        try:
            proc.wait(timeout=15)
        except subprocess.TimeoutExpired:
            proc.kill()
    want = expected_tools(docs, {"always", "read"})
    if not want:
        fail(f"found no tools for the read policy in {docs}")
    if tools != want:
        fail(f"tools/list differs from docs/mcp.md for policy read: extra {sorted(tools - want)}, missing {sorted(want - tools)}")
    ok(f"tools/list matches docs/mcp.md for HYPERWARD_POLICY=read: {sorted(tools)}")


def main(argv: list[str]) -> None:
    if len(argv) == 3 and argv[1] == "inspect":
        inspect(pathlib.Path(argv[2]))
    elif len(argv) == 2 and argv[1] == "import":
        import_check()
    elif len(argv) == 3 and argv[1] == "mcp":
        mcp_check(pathlib.Path(argv[2]))
    else:
        print(__doc__)
        raise SystemExit(2)


if __name__ == "__main__":
    main(sys.argv)
