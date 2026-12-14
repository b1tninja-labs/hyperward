"""get_thumbnail: the library function (checks on what the host returns) and, through the real DLL on the fake backend, the MCP tool."""

from __future__ import annotations

import base64
import importlib.util
import json
import os
import struct
import zlib
from typing import Any

import pytest
from test_mcp import run_server_case
from test_power import child

from hyperward import HyperWardError, get_thumbnail
from hyperward.errors import ErrorCode

FAKE = "00000000-0000-0000-0000-000000000001"
SIGNATURE = b"\x89PNG\r\n\x1a\n"


def png(width: int, height: int) -> bytes:
    def chunk(kind: bytes, data: bytes) -> bytes:
        return (
            struct.pack(">I", len(data))
            + kind
            + data
            + struct.pack(">I", zlib.crc32(kind + data))
        )

    rows = b"".join(b"\x00" + b"\x10\x20\x30" * width for _ in range(height))
    ihdr = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
    return (
        SIGNATURE
        + chunk(b"IHDR", ihdr)
        + chunk(b"IDAT", zlib.compress(rows))
        + chunk(b"IEND", b"")
    )


class StubLib:
    """Answers vm_thumbnail with a canned reply and records what it was asked."""

    def __init__(self, reply: dict[str, Any]) -> None:
        self.reply = reply
        self.asked: list[tuple[str, int, int]] = []

    def vm_thumbnail(self, vm_id: str, width: int, height: int) -> dict[str, Any]:
        self.asked.append((vm_id, width, height))
        return self.reply


def reply(
    data: bytes, width: int = 4, height: int = 3, fmt: str = "png"
) -> dict[str, Any]:
    return {
        "vm_id": FAKE,
        "width": width,
        "height": height,
        "format": fmt,
        "data": base64.b64encode(data).decode(),
    }


def test_a_good_reply_is_returned_and_decodes() -> None:
    lib = StubLib(reply(png(4, 3)))
    t = get_thumbnail(FAKE, lib=lib)  # type: ignore[arg-type]
    assert (t.width, t.height, t.format) == (4, 3, "png")
    assert t.png().startswith(SIGNATURE)
    assert lib.asked == [(FAKE, 0, 0)]  # 0 asks the host for its default size


def test_the_size_is_passed_down() -> None:
    lib = StubLib(reply(png(4, 3)))
    get_thumbnail(FAKE, 640, 480, lib=lib)  # type: ignore[arg-type]
    assert lib.asked == [(FAKE, 640, 480)]


@pytest.mark.parametrize("size", [(0, 10), (10, 0), (-5, 10), (641, 10), (10, 481)])
def test_a_size_outside_the_limits_is_refused_before_any_call(
    size: tuple[int, int],
) -> None:
    lib = StubLib(reply(png(4, 3)))
    with pytest.raises(HyperWardError) as err:
        get_thumbnail(FAKE, *size, lib=lib)  # type: ignore[arg-type]
    assert err.value.code is ErrorCode.INVALID_ARGUMENT
    assert lib.asked == []


@pytest.mark.parametrize(
    "bad",
    [
        reply(b"not a png"),
        reply(png(4, 3), fmt="rgb565"),
        reply(png(4, 3), width=641),
        reply(png(4, 3), height=0),
        reply(SIGNATURE + b"\x00" * (1024 * 1024)),
        {**reply(png(4, 3)), "data": "!!! not base64 !!!"},
    ],
)
def test_a_reply_that_is_not_a_png_within_the_limits_is_refused(
    bad: dict[str, Any],
) -> None:
    with pytest.raises(HyperWardError) as err:
        get_thumbnail(FAKE, lib=StubLib(bad))  # type: ignore[arg-type]
    assert err.value.code is ErrorCode.BACKEND_FAILURE


# ---- through the real DLL, on the fake backend --------------------------------------------------------------------

needs_dll = pytest.mark.skipif(
    not os.environ.get("HYPERWARD_NATIVE_DLL"),
    reason="set HYPERWARD_NATIVE_DLL to the built DLL",
)
needs_mcp = pytest.mark.skipif(
    importlib.util.find_spec("mcp") is None,
    reason="needs the mcp package (pip install mcp)",
)


@needs_dll
def test_the_dll_returns_a_png_of_the_requested_size_and_enforces_the_tier() -> None:
    out = child(
        f"""
        import hyperward
        from hyperward import HyperWardError, get_thumbnail
        t = get_thumbnail("fake-vm", 32, 16)
        print(t.width, t.height, t.format, t.png()[:8] == b"\\x89PNG\\r\\n\\x1a\\n")
        t = get_thumbnail("{FAKE}")
        print(t.width, t.height)
        try:
            get_thumbnail("{FAKE}", 641, 1)
        except HyperWardError as e:
            print(e.code.name)
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read",
    )
    assert out == ["32 16 png True", "320 240", "INVALID_ARGUMENT"]
    out = child(
        f"""
        from hyperward import HyperWardError, get_thumbnail
        try:
            get_thumbnail("{FAKE}")
        except HyperWardError as e:
            print(e.code.name)
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="operate",
    )
    assert out == ["POLICY_DENIED"]


@needs_dll
@needs_mcp
def test_the_mcp_tool_is_offered_with_read_and_returns_a_png() -> None:
    out = run_server_case(
        """
        names = [t.name for t in (await c.list_tools()).tools]
        print("get_thumbnail" in names)
        t = await call(c, "get_thumbnail", {"vm": "fake-vm", "width": 24, "height": 12})
        print(sorted(t))
        print(t["width"], t["height"], t["format"])
        import base64
        print(base64.b64decode(t["data"])[1:4])
        print((await call(c, "get_thumbnail", {"vm": "fake-vm", "width": 999})).startswith("ERROR") or "accepted")
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read",
    )
    assert out[0] == "True"
    assert json.loads(out[1].replace("'", '"')) == [
        "data",
        "format",
        "height",
        "vm",
        "width",
    ]
    assert out[2] == "24 12 png"
    assert out[3] == "b'PNG'"
    assert out[4] == "True"
    out = run_server_case(
        'print("get_thumbnail" in [t.name for t in (await c.list_tools()).tools])',
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="operate",
    )
    assert out == ["False"]
