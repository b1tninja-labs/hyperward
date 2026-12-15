"""Progress and cancellation of long calls, through the real DLL and the in-memory backend."""

from __future__ import annotations

import pytest
from test_mcp import run_server_case
from test_mcp import pytestmark as _mcp_marks
from test_power import child

pytestmark = _mcp_marks

POLICY = {"HYPERWARD_BACKEND": "fake", "HYPERWARD_POLICY": "read,provision"}


def test_a_long_tool_reports_the_job_percentage(
    tmp_path: pytest.TempPathFactory,
) -> None:
    out = run_server_case(
        f"""
        seen = []

        async def progress(value, total, message):
            seen.append((value, total))

        r = await c.call_tool("create_vhd", {{"path": {str(tmp_path / "d.vhdx")!r}, "size_gb": 1}}, progress_callback=progress)
        print(r.is_error)
        await asyncio.sleep(0.2)
        print(seen)
        schema = next(t for t in (await c.list_tools()).tools if t.name == "create_vhd").input_schema
        print(sorted(schema["properties"]))
        """,
        HYPERWARD_POLICY_PATHS=str(tmp_path),
        HYPERWARD_POLICY_LIMITS="disk_gb=8",
        **POLICY,
    )
    assert out == [
        "False",
        "[(0, 100), (50, 100), (100, 100)]",
        "['kind', 'path', 'size_gb']",
    ]


def test_an_observer_can_cancel_and_nothing_is_left(
    tmp_path: pytest.TempPathFactory,
) -> None:
    disk = str(tmp_path / "c.vhdx")
    out = child(
        f"""
from hyperward import HyperWardError, load
from hyperward.storage import create_vhd

lib = load()
try:
    with lib.watching(lambda percent: percent >= 50):
        create_vhd({disk!r}, 1, lib=lib)
except HyperWardError as ex:
    print(ex.code.name)
print(create_vhd({disk!r}, 1, lib=lib).path == {disk!r})
""",
        HYPERWARD_POLICY_PATHS=str(tmp_path),
        HYPERWARD_POLICY_LIMITS="disk_gb=8",
        **POLICY,
    )
    assert out == ["CANCELLED", "True"]


def test_cancelling_the_request_sets_the_observer_and_the_heartbeat_runs_without_one() -> (
    None
):
    out = child(
        """
import anyio, asyncio, contextlib, threading, time
import hyperward.mcp_server as server

class Ctx:
    def __init__(self): self.sent = []
    async def report_progress(self, value, total=None, message=None): self.sent.append((total, message))

class Watched:
    told = threading.Event()
    @contextlib.contextmanager
    def watching(self, observer):
        self.observer = observer
        yield

async def main():
    lib, ctx = Watched(), Ctx()
    def call():
        for _ in range(500):
            if lib.observer(10):
                lib.told.set()
                return "cancelled"
            time.sleep(0.01)
        return "ran on"
    # The SDK cancels a request by cancelling an anyio scope around the tool, so the test does the same.
    async with anyio.create_task_group() as outer:
        outer.start_soon(server._long, ctx, lib, call)
        await asyncio.sleep(0.1)
        outer.cancel_scope.cancel()
    print(lib.told.is_set())

    server.HEARTBEAT_SECONDS = 0.02
    ctx = Ctx()
    print(await server._long(ctx, object(), lambda: time.sleep(0.1) or "done"))
    print(bool(ctx.sent) and ctx.sent[0] == (None, "still running"))

asyncio.run(main())
""",
        HYPERWARD_BACKEND="fake",
    )
    assert out == ["True", "done", "True"]


def test_an_observer_that_raises_cancels_the_job_and_is_not_swallowed(
    tmp_path: pytest.TempPathFactory,
) -> None:
    disk = str(tmp_path / "r.vhdx")
    out = child(
        f"""
from hyperward import load
from hyperward.storage import create_vhd

def observer(percent):
    raise KeyboardInterrupt  # Ctrl+C lands here when the main thread is inside the callback

lib = load()
try:
    with lib.watching(observer):
        create_vhd({disk!r}, 1, lib=lib)
    print("ran on")
except KeyboardInterrupt:
    print("interrupted")
print(create_vhd({disk!r}, 1, lib=lib).path == {disk!r})
""",
        HYPERWARD_POLICY_PATHS=str(tmp_path),
        HYPERWARD_POLICY_LIMITS="disk_gb=8",
        **POLICY,
    )
    assert out == ["interrupted", "True"]
