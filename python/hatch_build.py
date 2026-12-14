"""Hatch build hook: the wheel carries a Windows DLL, so it is a platform wheel and cannot be built without it."""

from __future__ import annotations

import pathlib

from hatchling.builders.hooks.plugin.interface import BuildHookInterface

_DLL = pathlib.Path("hyperward") / "_bin" / "hyperward_native.dll"


class NativeWheelHook(BuildHookInterface):
    PLUGIN_NAME = "custom"

    def initialize(self, version: str, build_data: dict) -> None:
        if self.target_name != "wheel":
            return
        dll = pathlib.Path(self.root) / _DLL
        if not dll.is_file():
            raise RuntimeError(
                f"{_DLL} is missing. Run scripts/publish-native.ps1 first; "
                "a wheel without the DLL would install and then fail on import."
            )
        # Not pure Python, and not tied to one interpreter: ctypes loads the DLL, so any CPython 3 on 64-bit Windows works.
        build_data["pure_python"] = False
        build_data["tag"] = "py3-none-win_amd64"
        build_data["force_include"][str(dll)] = _DLL.as_posix()
