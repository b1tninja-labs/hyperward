"""The optional confirmation prompts (HYPERWARD_MCP_CONFIRM), driven by an in-memory MCP client through the real DLL."""

from __future__ import annotations

import pytest
from test_mcp import pytestmark as _mcp_marks
from test_mcp import run_server_case

pytestmark = _mcp_marks

# A client that answers every question with `answer`, recording what it was asked.
CLIENT = """
from mcp.types import ElicitResult
asked = []
answer = {answer}

async def on_elicit(context, params):
    asked.append(params.message)
    return ElicitResult(**answer)

async with Client(build_server(), elicitation_callback=on_elicit, **{client}) as c:
{body}
"""


def run_asking(body: str, answer: str, mode: str = "auto", **env: str) -> list[str]:
    indented = "\n".join("    " + line for line in body.strip("\n").splitlines())
    client = "{}" if mode == "auto" else repr({"mode": mode})
    return run_server_case(
        CLIENT.format(answer=answer, body=indented, client=client),
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,operate,destructive",
        **env,
    )


BODY = """
await call(c, "vm_power", {"vm": "fake-vm", "action": "start"})
print(len(asked))
print(await call(c, "vm_power", {"vm": "fake-vm", "action": "turn_off"}))
print((await call(c, "list_vms"))[0]["state"])
print(asked)
"""


@pytest.mark.parametrize("mode", ["auto", "legacy"])
def test_yes_runs_the_call_and_only_risky_calls_ask(mode: str) -> None:
    out = run_asking(
        BODY,
        '{"action": "accept", "content": {"confirm": True}}',
        mode,
        HYPERWARD_MCP_CONFIRM="destructive",
    )
    assert out[0] == "0"  # start asks nothing
    assert out[2] == "Off"
    assert "vm_power" in out[3] and "turn_off" in out[3] and "fake-vm" in out[3]


@pytest.mark.parametrize(
    "answer",
    [
        '{"action": "accept", "content": {"confirm": False}}',
        '{"action": "decline"}',
        '{"action": "cancel"}',
    ],
)
def test_anything_but_yes_does_nothing(answer: str) -> None:
    out = run_asking(BODY, answer, HYPERWARD_MCP_CONFIRM="destructive")
    assert "NOT_CONFIRMED" in out[1]
    assert out[2] == "Running"


def test_prompts_are_off_by_default() -> None:
    out = run_asking(BODY, '{"action": "decline"}')
    assert out[2] == "Off"
    assert out[3] == "[]"


def test_a_client_that_cannot_ask_is_refused() -> None:
    out = run_server_case(
        """
        await call(c, "vm_power", {"vm": "fake-vm", "action": "start"})
        print(await call(c, "vm_power", {"vm": "fake-vm", "action": "reset"}))
        schema = next(t for t in (await c.list_tools()).tools if t.name == "vm_power").input_schema
        print(sorted(schema["properties"]))
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,operate",
        HYPERWARD_MCP_CONFIRM="destructive",
    )
    assert "NOT_CONFIRMED" in out[0] and "cannot ask" in out[0]
    assert out[1] == "['action', 'expect_state', 'vm']"


def test_an_unknown_value_stops_the_server() -> None:
    out = run_server_case(
        """
        pass
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_MCP_CONFIRM="off",
    )
    assert out == []
    with pytest.raises(AssertionError, match="HYPERWARD_MCP_CONFIRM"):
        run_server_case("pass", HYPERWARD_BACKEND="fake", HYPERWARD_MCP_CONFIRM="yes")


def test_an_answer_does_not_carry_over_to_another_vm_that_took_the_name() -> None:
    out = run_server_case(
        """
        import dataclasses, uuid
        from hyperward import load
        from mcp.types import ElicitResult

        lib = load()
        real, moved, asked = lib.list_vms, [], []
        other = uuid.UUID(int=2)

        def list_vms():
            return [dataclasses.replace(v, id=other) for v in real()] if moved else real()

        lib.list_vms = list_vms

        async def on_elicit(context, params):
            asked.append(params.message)
            moved.append(True)  # while the person reads, the name comes to mean another VM
            return ElicitResult(action="accept", content={"confirm": True})

        async with Client(build_server(lib), elicitation_callback=on_elicit) as asking:
            await call(asking, "vm_power", {"vm": "fake-vm", "action": "reset"})
        print(len(asked))
        print(str(other) in asked[-1])
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,operate",
        HYPERWARD_MCP_CONFIRM="destructive",
    )
    assert out == ["2", "True"]
