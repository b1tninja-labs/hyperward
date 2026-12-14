"""Keyboard and mouse input to a VM's console, over Hyper-V's synthetic devices: no RDP and no agent in the guest.

Input can run anything in a logged-in guest, so everything that sends some needs the guest-exec tier on the VM;
get_screen_size needs read. The VM must be running. What is typed can be a password: no error raised here or below
repeats text, key names or scan codes, and hyperward's audit log records a length only. The program that calls this
(and, through MCP, the agent's transcript) still holds what it sent.

Pointer coordinates are pixels of the VM screen's current resolution (get_screen_size), origin top left. A thumbnail is
scaled, so scale a position read from one back up first.

Every function raises HyperWardError: POLICY_DENIED without the tier, INVALID_ARGUMENT for input outside the limits,
INVALID_STATE for a VM that is not running, NOT_FOUND, BACKEND_FAILURE.
"""

from __future__ import annotations

import uuid
from collections.abc import Sequence
from typing import Literal

from ._native import NativeLibrary, load
from .errors import ErrorCode, HyperWardError
from .models import ScreenSize
from .power import resolve

MAX_TEXT_CHARS = 512
"""The longest text one type_text takes, in UTF-16 units."""
MAX_CHORD_KEYS = 8
MAX_SCANCODES = 256
MAX_SCROLL = 100

MouseButton = Literal["left", "right", "middle"]
_BUTTONS: dict[str, int] = {"left": 1, "right": 2, "middle": 3}


def _invalid(message: str) -> HyperWardError:
    return HyperWardError(ErrorCode.INVALID_ARGUMENT, message)


def _int32(value: int, what: str) -> int:
    """ctypes would silently keep the low 32 bits of a larger number, so refuse one instead."""
    if not isinstance(value, int) or not -(2**31) <= value < 2**31:
        raise _invalid(f"{what} is a whole number.")
    return value


def resolve_unquoted(vm: str | uuid.UUID, lib: NativeLibrary) -> uuid.UUID:
    """The VM's id. The message for a name that matches nothing does not quote it: a caller that swapped the
    arguments of type_text would otherwise find the text in the error."""
    try:
        return resolve(vm, lib)
    except HyperWardError as ex:
        if ex.code is not ErrorCode.NOT_FOUND:
            raise
        raise HyperWardError(
            ErrorCode.NOT_FOUND,
            "No one VM has that name or id; list_vms shows the VMs.",
        ) from None


def get_screen_size(
    vm: str | uuid.UUID, *, lib: NativeLibrary | None = None
) -> ScreenSize:
    """The resolution of a running VM's screen (read tier)."""
    lib = lib or load()
    return ScreenSize.from_json(lib.vm_screen_size(str(resolve(vm, lib))))


def type_text(
    vm: str | uuid.UUID, text: str, *, lib: NativeLibrary | None = None
) -> None:
    """Types text, 1 to 512 characters, into whatever has the focus. Press Enter with press_keys."""
    if not isinstance(text, str) or not text:
        raise _invalid(f"The text is 1 to {MAX_TEXT_CHARS} characters.")
    # "surrogatepass" only so that counting cannot fail; a lone surrogate is refused further down.
    if len(text.encode("utf-16-le", "surrogatepass")) // 2 > MAX_TEXT_CHARS:
        raise _invalid(
            f"The text is 1 to {MAX_TEXT_CHARS} characters. Send longer text in several calls."
        )
    lib = lib or load()
    lib.vm_type_text(str(resolve_unquoted(vm, lib)), text)


def press_keys(
    vm: str | uuid.UUID,
    keys: str | Sequence[str],
    *,
    lib: NativeLibrary | None = None,
) -> None:
    """Presses one key, or a chord of up to 8 held together: press_keys(vm, "enter"), press_keys(vm, ["ctrl", "alt", "t"]).

    Names: ctrl, alt, shift, win, enter, tab, esc, space, backspace, delete, insert, home, end, pageup, pagedown, left,
    up, right, down, f1 to f24, a letter, a digit, or a virtual-key code as "0xNN". The host checks them.
    """
    chord = [keys] if isinstance(keys, str) else list(keys)
    if not 1 <= len(chord) <= MAX_CHORD_KEYS or not all(
        isinstance(k, str) and len(k) <= 32 for k in chord
    ):
        raise _invalid(f"A chord is 1 to {MAX_CHORD_KEYS} key names.")
    lib = lib or load()
    lib.vm_press_keys(str(resolve_unquoted(vm, lib)), chord)


def press_ctrl_alt_del(
    vm: str | uuid.UUID, *, lib: NativeLibrary | None = None
) -> None:
    """Sends Ctrl+Alt+Del."""
    lib = lib or load()
    lib.vm_ctrl_alt_del(str(resolve_unquoted(vm, lib)))


def type_scancodes(
    vm: str | uuid.UUID,
    scancodes: bytes | Sequence[int],
    *,
    lib: NativeLibrary | None = None,
) -> None:
    """Sends 1 to 256 raw keyboard scan code bytes."""
    if not 1 <= len(scancodes) <= MAX_SCANCODES or not all(
        isinstance(c, int) and 0 <= c <= 255 for c in scancodes
    ):
        raise _invalid(f"Scan codes are 1 to {MAX_SCANCODES} numbers, each 0 to 255.")
    lib = lib or load()
    lib.vm_type_scancodes(str(resolve_unquoted(vm, lib)), bytes(scancodes))


def move_mouse(
    vm: str | uuid.UUID, x: int, y: int, *, lib: NativeLibrary | None = None
) -> ScreenSize:
    """Moves the pointer to (x, y) in screen pixels, origin top left, and returns the screen size. Off screen is refused."""
    x, y = _int32(x, "x"), _int32(y, "y")
    lib = lib or load()
    return ScreenSize.from_json(lib.vm_mouse_move(str(resolve_unquoted(vm, lib)), x, y))


def click_mouse(
    vm: str | uuid.UUID,
    button: MouseButton | int = "left",
    *,
    lib: NativeLibrary | None = None,
) -> None:
    """Clicks "left", "right", "middle" or a button number (1 to 5) where the pointer is."""
    if isinstance(button, str):
        if button not in _BUTTONS:
            raise _invalid("A button is left, right, middle or a number from 1 to 5.")
        button = _BUTTONS[button]
    number = _int32(button, "button")
    lib = lib or load()
    lib.vm_mouse_click(str(resolve_unquoted(vm, lib)), number)


def scroll_mouse(
    vm: str | uuid.UUID, delta: int, *, lib: NativeLibrary | None = None
) -> None:
    """Turns the wheel by a relative amount, -100 to 100 and not 0."""
    delta = _int32(delta, "delta")
    lib = lib or load()
    lib.vm_mouse_scroll(str(resolve_unquoted(vm, lib)), delta)
