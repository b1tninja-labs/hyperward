"""Console keyboard and mouse input: the library's checks, the wire shapes, the MCP tools through the real DLL on the fake
backend, and that typed text reaches no error. The real-host test is skipped unless HYPERWARD_CONSOLE_VM names a VM.
"""

from __future__ import annotations

import os
from typing import Any

import pytest
from test_broker import make, ok
from test_mcp import run_server_case
from test_power import child

import hyperward
from hyperward import HyperWardError
from hyperward.errors import ErrorCode

FAKE = "00000000-0000-0000-0000-000000000001"
SECRET = "hunter2-S3cret!"


class Recording:
    """Stands in for the library: records every console call."""

    def __init__(self) -> None:
        self.calls: list[tuple[Any, ...]] = []

    def __getattr__(self, name: str) -> Any:
        if not name.startswith("vm_"):
            raise AttributeError(name)

        def call(*args: Any) -> Any:
            self.calls.append((name, *args))
            return {"vm_id": FAKE, "width": 800, "height": 600}

        return call


def test_the_functions_pass_their_input_down() -> None:
    lib: Any = Recording()
    hyperward.type_text(FAKE, "abc", lib=lib)
    hyperward.press_keys(FAKE, "enter", lib=lib)
    hyperward.press_keys(FAKE, ["ctrl", "l"], lib=lib)
    hyperward.press_ctrl_alt_del(FAKE, lib=lib)
    hyperward.type_scancodes(FAKE, [30, 158], lib=lib)
    assert hyperward.move_mouse(FAKE, 5, 6, lib=lib).width == 800
    hyperward.click_mouse(FAKE, lib=lib)
    hyperward.click_mouse(FAKE, "right", lib=lib)
    hyperward.scroll_mouse(FAKE, -2, lib=lib)
    assert hyperward.get_screen_size(FAKE, lib=lib).height == 600
    assert lib.calls == [
        ("vm_type_text", FAKE, "abc"),
        ("vm_press_keys", FAKE, ["enter"]),
        ("vm_press_keys", FAKE, ["ctrl", "l"]),
        ("vm_ctrl_alt_del", FAKE),
        ("vm_type_scancodes", FAKE, b"\x1e\x9e"),
        ("vm_mouse_move", FAKE, 5, 6),
        ("vm_mouse_click", FAKE, 1),
        ("vm_mouse_click", FAKE, 2),
        ("vm_mouse_scroll", FAKE, -2),
        ("vm_screen_size", FAKE),
    ]


@pytest.mark.parametrize(
    "call",
    [
        lambda lib: hyperward.type_text(FAKE, "", lib=lib),
        lambda lib: hyperward.type_text(FAKE, SECRET * 40, lib=lib),
        lambda lib: hyperward.type_text(FAKE, "\U0001f600" * 257, lib=lib),
        lambda lib: hyperward.press_keys(FAKE, [], lib=lib),
        lambda lib: hyperward.press_keys(FAKE, ["a"] * 9, lib=lib),
        lambda lib: hyperward.press_keys(FAKE, SECRET * 3, lib=lib),
        lambda lib: hyperward.type_scancodes(FAKE, [256], lib=lib),
        lambda lib: hyperward.type_scancodes(FAKE, [0] * 257, lib=lib),
        lambda lib: hyperward.move_mouse(FAKE, 2**32 + 1, 0, lib=lib),
        lambda lib: hyperward.click_mouse(FAKE, "fourth", lib=lib),  # type: ignore[arg-type]
        lambda lib: hyperward.scroll_mouse(FAKE, 2**40, lib=lib),
    ],
)
def test_input_outside_the_limits_is_refused_without_quoting_it(call: Any) -> None:
    lib: Any = Recording()
    with pytest.raises(HyperWardError) as caught:
        call(lib)
    assert caught.value.code is ErrorCode.INVALID_ARGUMENT
    assert SECRET not in str(caught.value) and SECRET not in repr(caught.value)
    assert lib.calls == []


def test_swapped_arguments_do_not_put_the_text_in_the_error() -> None:
    lib: Any = Recording()
    lib.list_vms = list
    with pytest.raises(HyperWardError) as caught:
        hyperward.type_text(SECRET, "vm-name", lib=lib)
    assert caught.value.code is ErrorCode.NOT_FOUND
    assert SECRET not in str(caught.value) and caught.value.__suppress_context__


def test_the_broker_requests() -> None:
    lib, log = make(lambda r: ok({"vm_id": FAKE, "width": 2, "height": 2}))
    hyperward.type_text(FAKE, "abc", lib=lib)
    hyperward.press_keys(FAKE, ["alt", "f4"], lib=lib)
    hyperward.press_ctrl_alt_del(FAKE, lib=lib)
    hyperward.type_scancodes(FAKE, b"\x01", lib=lib)
    hyperward.move_mouse(FAKE, 0, 1, lib=lib)
    hyperward.click_mouse(FAKE, "middle", lib=lib)
    hyperward.scroll_mouse(FAKE, 3, lib=lib)
    hyperward.get_screen_size(FAKE, lib=lib)
    assert log == [
        {"op": "type_text", "vm": FAKE, "text": "abc"},
        {"op": "press_keys", "vm": FAKE, "keys": ["alt", "f4"]},
        {"op": "press_ctrl_alt_del", "vm": FAKE},
        {"op": "type_scancodes", "vm": FAKE, "scancodes": [1]},
        {"op": "move_mouse", "vm": FAKE, "x": 0, "y": 1},
        {"op": "click_mouse", "vm": FAKE, "button": 3},
        {"op": "scroll_mouse", "vm": FAKE, "delta": 3},
        {"op": "get_screen_size", "vm": FAKE},
    ]


def test_through_the_real_dll_on_the_fake_backend() -> None:
    out = child(
        f"""
import hyperward
from hyperward import HyperWardError

vm = "fake-vm"
try:
    hyperward.type_text(vm, "{SECRET}")
except HyperWardError as ex:
    print(ex.code.name, "{SECRET}" in str(ex))
hyperward.power(vm, "start")
s = hyperward.get_screen_size(vm)
print(s.width, s.height)
hyperward.type_text(vm, "{SECRET}")
hyperward.press_keys(vm, ["ctrl", "alt", "f4"])
hyperward.press_ctrl_alt_del(vm)
hyperward.type_scancodes(vm, [30, 158])
print(hyperward.move_mouse(vm, 10, 10).width)
hyperward.click_mouse(vm, "left")
hyperward.scroll_mouse(vm, -3)
for bad in (
    lambda: hyperward.press_keys(vm, ["{SECRET}"]),
    lambda: hyperward.type_text(vm, "{SECRET}\\x00"),
    lambda: hyperward.type_text(vm, "{SECRET}\\ud800"),
    lambda: hyperward.move_mouse(vm, s.width, 0),
):
    try:
        bad()
    except HyperWardError as ex:
        print(ex.code.name, "{SECRET}" in str(ex) or "{SECRET}" in repr(ex))
""",
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,operate,guest-exec",
    )
    assert out == [
        "INVALID_STATE False",
        "1024 768",
        "1024",
        "INVALID_ARGUMENT False",
        "INVALID_ARGUMENT False",
        "INVALID_ARGUMENT False",
        "INVALID_ARGUMENT False",
    ]


def test_the_mcp_tools_need_guest_exec() -> None:
    body = """
    names = {t.name for t in (await c.list_tools()).tools}
    wanted = {"type_text", "press_keys", "press_ctrl_alt_del", "type_scancodes", "move_mouse", "click_mouse", "scroll_mouse"}
    print(sorted(names & wanted) == sorted(wanted), not names & wanted, "get_screen_size" in names)
    """
    assert run_server_case(
        body, HYPERWARD_BACKEND="fake", HYPERWARD_POLICY="read,operate,provision"
    ) == ["False True True"]
    assert run_server_case(
        body, HYPERWARD_BACKEND="fake", HYPERWARD_POLICY="read,guest-exec"
    ) == ["True False True"]


def test_the_mcp_tools_type_and_click() -> None:
    out = run_server_case(
        """
        await call(c, "vm_power", {"vm": "fake-vm", "action": "start"})
        print((await call(c, "get_screen_size", {"vm": "fake-vm"}))["width"])
        print((await call(c, "type_text", {"vm": "fake-vm", "text": "[1] null"}))["typed_chars"])
        print((await call(c, "type_text", {"vm": "fake-vm", "text": "null"}))["typed_chars"])
        print((await call(c, "press_keys", {"vm": "fake-vm", "keys": ["enter"]}))["keys"])
        await call(c, "press_ctrl_alt_del", {"vm": "fake-vm"})
        print((await call(c, "type_scancodes", {"vm": "fake-vm", "scancodes": [30]}))["scancodes"])
        print((await call(c, "move_mouse", {"vm": "fake-vm", "x": 1, "y": 2}))["height"])
        print((await call(c, "click_mouse", {"vm": "fake-vm"}))["button"])
        print((await call(c, "scroll_mouse", {"vm": "fake-vm", "delta": 1}))["delta"])
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,operate,guest-exec",
    )
    assert out == ["1024", "8", "4", "1", "1", "768", "left", "1"]


def test_no_mcp_error_quotes_what_was_to_be_typed() -> None:
    """Argument errors come from the SDK, before the tool runs: missing, misnamed and wrongly typed arguments included."""
    out = run_server_case(
        f"""
        S = "{SECRET}"
        for tool, args in [
            ("type_text", {{"vm": "fake-vm", "txet": S}}),
            ("type_text", {{"text": S}}),
            ("type_text", {{"vm": "fake-vm", "text": [S]}}),
            ("type_text", {{"vm": "fake-vm", "text": {{S: 1}}}}),
            ("type_text", {{"vm": "v" * 300, "text": S}}),
            ("type_text", {{"vm": "fake-vm", "text": S * 100}}),
            ("type_text", {{"vm": S, "text": "x"}}),
            ("type_text", {{"vm": "fake-vm", "text": S}}),
            ("press_keys", {{"vm": "fake-vm", "keys": S}}),
            ("press_keys", {{"vm": "fake-vm", "keys": [S]}}),
            ("type_scancodes", {{"vm": "fake-vm", "scancodes": [S]}}),
        ]:
            r = await c.call_tool(tool, args)
            text = " ".join(getattr(part, "text", "") for part in r.content)
            print(r.is_error, S in text)
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,guest-exec",
    )
    assert out == ["True False"] * 11


@pytest.mark.skipif(
    not os.environ.get("HYPERWARD_CONSOLE_VM"),
    reason="set HYPERWARD_CONSOLE_VM to a running VM you own: this moves its pointer and presses Shift",
)
def test_on_a_real_host() -> None:
    """Sends input to the VM HYPERWARD_CONSOLE_VM names, and to no other. Needs Hyper-V rights, no broker and no fake
    backend. The input is chosen to change nothing: the pointer to the middle of the screen and one press of Shift."""
    out = child(
        """
import os
import hyperward

vm = os.environ["HYPERWARD_CONSOLE_VM"]
s = hyperward.get_screen_size(vm)
print(s.width > 0 and s.height > 0)
hyperward.move_mouse(vm, s.width // 2, s.height // 2)
hyperward.press_keys(vm, "shift")
print("sent")
""",
        HYPERWARD_POLICY="read,guest-exec",
    )
    assert out == ["True", "sent"]
