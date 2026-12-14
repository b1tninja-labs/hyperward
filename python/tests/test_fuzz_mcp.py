"""Seeded randomised calls to every MCP tool, with arguments that are wrong in every way a caller can manage.

Each case runs a child process (policy is read from the environment when the DLL is first used) that drives the server
through an in-memory MCP client against the fake backend; see _fuzz_mcp_child.py for what counts as a violation. The seed
is fixed and printed in every failure: HYPERWARD_FUZZ_SEED=<seed> replays it, and HYPERWARD_FUZZ_ITERATIONS raises the
count (default below, a few seconds per policy).
"""

from __future__ import annotations

import importlib.util
import json
import os
import pathlib
import sys
from typing import Any

import pytest
from test_power import child

pytestmark = [
    pytest.mark.skipif(
        not os.environ.get("HYPERWARD_NATIVE_DLL"),
        reason="set HYPERWARD_NATIVE_DLL to the built DLL",
    ),
    pytest.mark.skipif(
        importlib.util.find_spec("mcp") is None,
        reason="needs the mcp package (pip install mcp)",
    ),
]

DEFAULT_ITERATIONS = 600
ITERATIONS = int(os.environ.get("HYPERWARD_FUZZ_ITERATIONS") or DEFAULT_ITERATIONS)
SEED = int(os.environ.get("HYPERWARD_FUZZ_SEED") or 0x48595045)
_TESTS = str(pathlib.Path(__file__).resolve().parent)
ALL_TIERS = "read,operate,provision,guest-exec,destructive"


def fuzz(policy: str, all_tools: list[str] | None = None) -> dict[str, Any]:
    out = child(
        f"""
        import sys
        sys.path.insert(0, {_TESTS!r})
        import asyncio
        import _fuzz_mcp_child
        asyncio.run(_fuzz_mcp_child.main())
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY=policy,
        HYPERWARD_FUZZ_SEED=str(SEED),
        HYPERWARD_FUZZ_ITERATIONS=str(ITERATIONS),
        HYPERWARD_FUZZ_ALL_TOOLS=",".join(all_tools or []),
    )
    line = next(x for x in reversed(out) if x.startswith('{"violations"'))
    return json.loads(line)  # type: ignore[no-any-return]


def assert_clean(policy: str, report: dict[str, Any]) -> None:
    if report["violations"]:
        lines = "\n".join(
            f"  iteration {v['iteration']} {v['tool']!r}: {v['why']}\n    args: {v['args']}"
            for v in report["violations"][:10]
        )
        pytest.fail(
            f"[fuzz mcp policy={policy} seed={SEED}] {len(report['violations'])} violations:\n{lines}",
            pytrace=False,
        )
    assert report["successes"] > 0 and report["errors"] > 0, report


@pytest.fixture(scope="module")
def all_tiers_report() -> dict[str, Any]:
    """The run with every tier granted: the one server that offers every tool, so also the list of their names."""
    report = fuzz(ALL_TIERS)
    assert_clean(ALL_TIERS, report)
    return report


def test_every_tool_survives_hostile_arguments_with_every_tier_granted(
    all_tiers_report: dict[str, Any],
) -> None:
    assert "delete_vm" in all_tiers_report["offered"]
    assert "guest_run" in all_tiers_report["offered"]
    assert len(all_tiers_report["offered"]) >= 38


@pytest.mark.parametrize("policy", ["read", "read,guest-exec"])
def test_a_tool_the_policy_does_not_grant_is_refused_as_unknown_and_changes_nothing(
    policy: str, all_tiers_report: dict[str, Any]
) -> None:
    report = fuzz(policy, all_tools=all_tiers_report["offered"])
    assert_clean(policy, report)
    # Most draws were of tools this policy does not offer, and every one of them was refused as unknown.
    assert report["unknown"] > report["calls"] // 3, report
    # Nothing the fuzz sent changed the one VM: without operate nothing can start it, and without provision nothing adds one.
    assert report["final_states"] == ["Off"], report


def test_the_checks_themselves_catch_a_leak_and_a_missing_marker() -> None:
    """A fuzz that cannot fail proves nothing: the detectors are shown the things they exist to catch."""
    sys.path.insert(0, _TESTS)
    try:
        import _fuzz_mcp_child as f
    finally:
        sys.path.remove(_TESTS)

    ok = "Error executing tool vm_power: NOT_FOUND: No VM is named 'x'. (untrusted)"
    assert f.check_error(ok, {}) == []
    assert f.check_error(
        'Traceback (most recent call last):\n  File "x.py", line 3, in f', {}
    )
    assert f.check_error(
        "Error executing tool vm_power: NOT_FOUND: see site-packages/mcp", {}
    )
    assert f.check_error("Error executing tool vm_power: NOT_FOUND: bad ‮ name", {})
    assert f.check_error("KeyError: 'vm'", {})
    assert f.check_error(f"Error executing tool x: INTERNAL: {f.INTERNAL_ROOTS[0]}", {})
    assert f.raw_controls({"name": "a‮b", "list": ["ok", "\x00"]}) == ["‮", "\x00"]
    assert f.carries_marker({"untrusted_text": f.UNTRUSTED_TEXT})
    assert not f.carries_marker({"name": "x"})
