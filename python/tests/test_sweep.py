"""Cases added by the mutation sweep (docs/mutation-sweep.md): limits and rules of the MCP layer that no test pinned.

All of these run in process against stubs, so they need neither the DLL nor Hyper-V.
"""

from __future__ import annotations

import asyncio
import importlib.util
import json
from typing import Any

import pytest

from hyperward import ErrorCode, HyperWardError

pytestmark = pytest.mark.skipif(
    importlib.util.find_spec("mcp") is None,
    reason="needs the mcp package (pip install mcp)",
)

from hyperward.mcp_server import (  # noqa: E402
    MAX_ARG_CHARS,
    MAX_ARGS,
    MAX_ERROR_CHARS,
    MAX_INPUT_CHARS,
    MAX_FIELD_CHARS,
    MAX_OUTPUT_CHARS,
    MAX_PROCESSES,
    MAX_SESSIONS,
    _check_argv,
    _clean,
    _Registry,
    _text,
    build_server,
)
from test_untrusted_text import VM_ID, StubLibrary  # noqa: E402


class FakeGuest:
    def __init__(self) -> None:
        self.closed = 0

    def close(self) -> None:
        self.closed += 1


class FakeProcess:
    def __init__(self) -> None:
        self.killed = 0

    def kill(self) -> None:
        self.killed += 1


def test_the_session_cap_is_four_and_a_refused_session_is_closed() -> None:
    assert MAX_SESSIONS == 4
    registry = _Registry()
    for _ in range(MAX_SESSIONS):
        registry.add_session(FakeGuest(), VM_ID)  # type: ignore[arg-type]
    refused = FakeGuest()
    with pytest.raises(HyperWardError) as ex:
        registry.add_session(refused, VM_ID)  # type: ignore[arg-type]
    assert ex.value.code == ErrorCode.INVALID_ARGUMENT
    assert refused.closed == 1
    assert len(registry.sessions) == MAX_SESSIONS


def test_the_process_cap_is_sixteen_and_a_refused_process_is_killed() -> None:
    assert MAX_PROCESSES == 16
    registry = _Registry()
    for _ in range(MAX_PROCESSES):
        registry.add_process(FakeProcess(), "s-1")  # type: ignore[arg-type]
    refused = FakeProcess()
    with pytest.raises(HyperWardError) as ex:
        registry.add_process(refused, "s-1")  # type: ignore[arg-type]
    assert ex.value.code == ErrorCode.INVALID_ARGUMENT
    assert refused.killed == 1
    assert len(registry.processes) == MAX_PROCESSES


def test_closing_a_session_closes_the_guest_and_forgets_only_its_own_processes() -> (
    None
):
    registry = _Registry()
    one, two = FakeGuest(), FakeGuest()
    s1 = registry.add_session(one, VM_ID)  # type: ignore[arg-type]
    s2 = registry.add_session(two, VM_ID)  # type: ignore[arg-type]
    registry.add_process(FakeProcess(), s1)  # type: ignore[arg-type]
    registry.add_process(FakeProcess(), s1)  # type: ignore[arg-type]
    keep = registry.add_process(FakeProcess(), s2)  # type: ignore[arg-type]
    assert registry.close_session(s1) == 2
    assert (one.closed, two.closed) == (1, 0)
    assert list(registry.processes) == [keep]
    with pytest.raises(HyperWardError) as ex:
        registry.close_session(s1)
    assert ex.value.code == ErrorCode.NOT_FOUND


def test_output_is_cut_at_the_limit_and_only_beyond_it_is_flagged() -> None:
    assert MAX_OUTPUT_CHARS == 65536
    exact = "a" * MAX_OUTPUT_CHARS
    assert _text(exact.encode()) == (exact, False)
    text, cut = _text((exact + "b").encode())
    assert (text, cut) == (exact, True)
    assert len(_text(("x" * (MAX_OUTPUT_CHARS * 2)).encode())[0]) == MAX_OUTPUT_CHARS


def test_an_argument_may_be_32768_characters_and_not_more() -> None:
    assert MAX_ARG_CHARS == 32768
    _check_argv(["prog", "a" * MAX_ARG_CHARS])
    for bad in (["prog", "a" * (MAX_ARG_CHARS + 1)], [], [""], ["", "x"]):
        with pytest.raises(HyperWardError) as ex:
            _check_argv(bad)
        assert ex.value.code == ErrorCode.INVALID_ARGUMENT


def test_a_value_exactly_at_the_limit_is_not_marked_and_one_more_is() -> None:
    assert MAX_FIELD_CHARS == 300
    assert _clean("a" * MAX_FIELD_CHARS) == "a" * MAX_FIELD_CHARS
    assert (
        _clean("a" * (MAX_FIELD_CHARS + 1))
        == "a" * MAX_FIELD_CHARS + "...[truncated, 1 more characters]"
    )
    assert _clean("abcdef", 3) == "abc...[truncated, 3 more characters]"
    assert _clean(None) is None


@pytest.mark.parametrize(
    ("char", "escape"),
    [
        ("\u0007", "\\u0007"),  # Cc
        ("​", "\\u200b"),  # Cf, zero-width space
        ("‮", "\\u202e"),  # Cf, right-to-left override
        ("\ud800", "\\ud800"),  # Cs, a lone surrogate
        ("", "\\ue000"),  # Co, private use
        ("͸", "\\u0378"),  # Cn, unassigned
        (" ", "\\u2028"),  # Zl
        (" ", "\\u2029"),  # Zp
        ("\U000e0001", "\\U000e0001"),  # Cf outside the basic plane
    ],
)
def test_every_escaped_category_is_replaced_by_a_visible_escape(
    char: str, escape: str
) -> None:
    assert _clean(f"a{char}b") == f"a{escape}b"


def test_ordinary_text_in_other_scripts_and_emoji_is_unchanged() -> None:
    text = "vm éè 中文 \U0001f600 م"
    assert _clean(text) == text


class ScopedStub(StubLibrary):
    def policy_get(self) -> str:
        return json.dumps(
            {"tiers": ["read", "operate", "provision", "destructive"], "vms": [VM_ID]}
        )


class UnscopedAll(StubLibrary):
    def policy_get(self) -> str:
        return json.dumps(
            {"tiers": ["read", "operate", "provision", "destructive"], "vms": None}
        )


def tool_names(lib: Any) -> set[str]:
    from mcp.client import Client

    async def go() -> set[str]:
        async with Client(build_server(lib)) as c:
            return {t.name for t in (await c.list_tools()).tools}

    return asyncio.run(go())


def test_tools_that_name_no_vm_are_not_offered_under_a_vm_scope_but_vm_tools_are() -> (
    None
):
    scoped = tool_names(ScopedStub("n"))
    no_vm = {
        "create_vm",
        "import_vm",
        "create_vswitch",
        "delete_vswitch",
        "create_vhd",
        "set_host_enhanced_session_mode",
    }
    assert not (scoped & no_vm)
    assert {
        "modify_vm",
        "delete_vm",
        "export_vm",
        "add_vm_nic",
        "attach_vm_disk",
    } <= scoped
    assert {"create_vm", "import_vm", "create_vswitch"} <= tool_names(UnscopedAll("n"))


def test_the_documented_limits_are_the_numbers_in_the_threat_model() -> None:
    assert (MAX_ARGS, MAX_ERROR_CHARS, MAX_INPUT_CHARS) == (256, 2000, 1_000_000)
