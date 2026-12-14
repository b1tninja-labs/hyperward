"""Entry point of the hyperward-mcp script.

The MCP server is an optional extra. The library (and the broker client) work without it, so this module imports nothing from
the extra until it runs, and says what to install instead of showing a traceback.
"""

from __future__ import annotations

import sys

# The top-level packages the `mcp` extra brings in that the server imports.
_EXTRA = frozenset({"mcp", "mcp_types", "pydantic", "anyio"})

INSTALL_HINT = 'hyperward-mcp needs the optional MCP extra, which is not installed: pip install "hyperward[mcp]"'


def main(argv: list[str] | None = None) -> int:
    try:
        from .mcp_server import main as serve
    except ModuleNotFoundError as ex:
        if (ex.name or "").split(".")[0] not in _EXTRA:
            raise
        print(INSTALL_HINT, file=sys.stderr)
        return 2
    return serve(argv)


if __name__ == "__main__":
    raise SystemExit(main())
