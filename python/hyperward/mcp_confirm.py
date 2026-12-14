"""Optional confirmation prompts of the MCP server (MCP elicitation).

With HYPERWARD_MCP_CONFIRM=destructive the server asks the person at the client before a call that loses state or detaches
something. It is off by default. A client that cannot ask is refused, so turning it on never silently does nothing.

This is a guard against a mistaken agent, not a security boundary: the answer comes from the client program, and a client
that answers for the person approves whatever it likes. Operator approval at the broker is the boundary (docs/policy.md).
"""

from __future__ import annotations

import inspect
import os
from collections.abc import Awaitable, Callable, Mapping
from typing import Annotated, Any

from mcp.server.elicitation import AcceptedElicitation, ElicitationResult
from mcp.server.mcpserver import Context
from mcp.server.mcpserver.exceptions import ToolError
from mcp.server.mcpserver.resolve import Elicit, Resolve
from pydantic import BaseModel, Field

VARIABLE = "HYPERWARD_MCP_CONFIRM"

# The tools that ask. The value says whether this particular call needs it, given the tool's arguments.
ASKS: Mapping[str, Callable[[Mapping[str, Any]], bool]] = {
    "delete_vm": lambda a: True,
    "delete_vm_checkpoint": lambda a: True,
    "delete_vswitch": lambda a: True,
    "apply_vm_checkpoint": lambda a: True,
    "vm_power": lambda a: (
        str(getattr(a["action"], "value", a["action"])) in {"turn_off", "reset"}
    ),
    "detach_vm_disk": lambda a: True,
    "remove_vm_dvd_drive": lambda a: True,
    "remove_vm_nic": lambda a: True,
    "disconnect_vm_nic": lambda a: True,
    "set_host_enhanced_session_mode": lambda a: True,
}

# The parameter added to a tool that asks. The SDK fills it; the agent never sees it in the tool's schema.
PARAMETER = "confirmation"


class Confirmation(BaseModel):
    confirm: bool = Field(description="Do it?")


def enabled() -> bool:
    """True when the operator asked for prompts. A value this server does not know stops it from starting, so a typo
    cannot leave the prompts off."""
    value = os.environ.get(VARIABLE, "").strip().lower()
    if value in {"", "off"}:
        return False
    if value == "destructive":
        return True
    raise ValueError(f"{VARIABLE} must be 'off' or 'destructive'")


def add_prompt(
    tool: Callable[..., Awaitable[Any]],
    describe: Callable[[str, Mapping[str, Any]], Awaitable[str]],
) -> Callable[..., Awaitable[Any]]:
    """Returns `tool` with a question in front of it. `describe` turns the tool's name and arguments into the text the
    person reads; it must clean any text that came from outside."""
    name = tool.__name__
    needed = ASKS[name]
    # Annotations are text in the server's module; they are evaluated there, since the wrappers below live in this one.
    signature = inspect.signature(tool, eval_str=True)

    async def ask(
        ctx: Context, **arguments: Any
    ) -> Confirmation | Elicit[Confirmation]:
        if not needed(arguments):
            return Confirmation(confirm=True)
        capabilities = ctx.client_capabilities
        if capabilities is None or capabilities.elicitation is None:
            raise ToolError(
                f"NOT_CONFIRMED: the operator requires a person to confirm {name} ({VARIABLE}), and this MCP client "
                "cannot ask. Nothing was done."
            )
        return Elicit(await describe(name, arguments), Confirmation)

    # The SDK reads the resolver's parameters by name, so it gets the tool's own argument names.
    ask.__signature__ = inspect.Signature(  # type: ignore[attr-defined]
        [
            inspect.Parameter("ctx", inspect.Parameter.KEYWORD_ONLY),
            *(
                inspect.Parameter(p, inspect.Parameter.KEYWORD_ONLY)
                for p in signature.parameters
            ),
        ]
    )
    ask.__annotations__ = {
        "ctx": Context,
        "return": Confirmation | Elicit[Confirmation],
    }
    ask.__qualname__ = f"confirm_{name}"

    async def asked(*args: Any, **kwargs: Any) -> Any:
        answer = kwargs.pop(PARAMETER)
        if not (isinstance(answer, AcceptedElicitation) and answer.data.confirm):
            raise ToolError(
                f"NOT_CONFIRMED: the person did not confirm {name}. Nothing was done."
            )
        return await tool(*args, **kwargs)

    annotation = Annotated[ElicitationResult[Confirmation], Resolve(ask)]
    asked.__name__ = name
    asked.__qualname__ = tool.__qualname__
    asked.__module__ = tool.__module__
    asked.__doc__ = f"{(tool.__doc__ or '').rstrip()} The person at the client may be asked to confirm; NOT_CONFIRMED means nothing was done."
    asked.__signature__ = signature.replace(  # type: ignore[attr-defined]
        parameters=[
            *signature.parameters.values(),
            inspect.Parameter(
                PARAMETER, inspect.Parameter.KEYWORD_ONLY, annotation=annotation
            ),
        ]
    )
    asked.__annotations__ = {
        **{p.name: p.annotation for p in signature.parameters.values()},
        PARAMETER: annotation,
        "return": signature.return_annotation,
    }
    return asked
